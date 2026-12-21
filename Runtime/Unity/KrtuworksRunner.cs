#nullable enable
using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Scripting;

namespace Krtuworks.Unity
{
    /// <summary>
    /// The hidden object that tells the SDK what happens to the app: going to the background and back (the
    /// session's active time, writing what waits), the network coming back, quitting (the level in play ends
    /// as a quit, the session ends; quitting waits up to two seconds for it), and the iOS sign-in session's
    /// answer (the native plugin sends it here by name). It also times the SDK's waits, frame by frame
    /// (<see cref="Delay"/>): WebGL has no threads, so <c>Task.Delay</c>'s timer would never fire there.
    /// </summary>
    [Preserve]
    public sealed class KrtuworksRunner : MonoBehaviour
    {
        internal const string ObjectName = "KrtuworksRunner";
        const float QuitWaitSeconds = 2f;

        KrtuworksClient? client;
        NetworkReachability reachability;
        float nextReachabilityCheck;
        bool shutDown;
        float quitAsked = -1;
        bool paused;
        bool focused = true;

        static KrtuworksRunner? instance;

        sealed class Wait
        {
            internal long DueMs;
            internal TaskCompletionSource<bool> Done = new TaskCompletionSource<bool>();
            internal CancellationTokenRegistration Registration;
        }

        static readonly Stopwatch Clock = Stopwatch.StartNew();
        static readonly List<Wait> Waits = new List<Wait>();

        /// <summary>The SDK's wait: completes on the first frame after `span` has passed (or when `cancel` fires).</summary>
        internal static Task Delay(TimeSpan span, CancellationToken cancel)
        {
            if (cancel.IsCancellationRequested) return Task.FromCanceled(cancel);
            var wait = new Wait { DueMs = Clock.ElapsedMilliseconds + (long)span.TotalMilliseconds };
            if (cancel.CanBeCanceled) wait.Registration = cancel.Register(() => wait.Done.TrySetCanceled(cancel));
            lock (Waits) Waits.Add(wait);
            return wait.Done.Task;
        }

        static void FinishDueWaits()
        {
            var now = Clock.ElapsedMilliseconds;
            List<Wait> due;
            lock (Waits)
            {
                due = Waits.FindAll(w => w.DueMs <= now || w.Done.Task.IsCompleted);
                Waits.RemoveAll(w => w.DueMs <= now || w.Done.Task.IsCompleted);
            }
            foreach (var wait in due)
            {
                wait.Registration.Dispose();
                wait.Done.TrySetResult(true);
            }
        }

        /// <summary>A picture asked for by a crash report, taken on the main thread at the end of a frame.</summary>
        sealed class Shot
        {
            internal int Edge;
            internal int Quality;
            internal readonly TaskCompletionSource<byte[]?> Done = new TaskCompletionSource<byte[]?>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        static readonly ConcurrentQueue<Shot> Shots = new ConcurrentQueue<Shot>();

        /// <summary>
        /// The frame being shown as a JPEG of at most `edge` pixels on its longest side (the engine's capture is scaled down on the GPU).
        /// May be asked from any thread; it is taken on the main thread, so it waits for the main thread's next frame.
        /// </summary>
        internal static Task<byte[]?> CaptureScaled(int edge, int quality)
        {
            var shot = new Shot { Edge = edge, Quality = quality };
            Shots.Enqueue(shot);
            return shot.Done.Task;
        }

        internal static KrtuworksRunner Create()
        {
            if (instance != null) return instance;
            var host = new GameObject(ObjectName) { hideFlags = HideFlags.HideInHierarchy };
            DontDestroyOnLoad(host);
            return instance = host.AddComponent<KrtuworksRunner>();
        }

        internal void Attach(KrtuworksClient attached)
        {
            client = attached;
            reachability = Application.internetReachability;
            Application.wantsToQuit += WantsToQuit;
            Application.deepLinkActivated += MobileSignIn.DeepLink;
            Application.lowMemory += OnLowMemory;
        }

        void OnDestroy()
        {
            Application.wantsToQuit -= WantsToQuit;
            Application.deepLinkActivated -= MobileSignIn.DeepLink;
            Application.lowMemory -= OnLowMemory;
            KrtuworksCrashHooks.Uninstall();
            KrtuworksAvatars.Clear();
        }

        void OnLowMemory() => client?.NoteLowMemory();

        void OnApplicationPause(bool isPaused)
        {
            paused = isPaused;
            client?.SetForeground(!isPaused);
            client?.SetInFront(focused && !paused);
            if (!isPaused) MobileSignIn.Resumed();
        }

        /// <summary>A window that lost focus may stop its loop: that is no hang.</summary>
        void OnApplicationFocus(bool hasFocus)
        {
            focused = hasFocus;
            client?.SetInFront(focused && !paused);
        }

        void Update()
        {
            FinishDueWaits();
            while (Shots.TryDequeue(out var shot)) StartCoroutine(TakeShot(shot));
            if (client == null) return;
            client.StampMainLoop();
            if (quitAsked >= 0 && (shutDown || Time.realtimeSinceStartup - quitAsked > QuitWaitSeconds))
            {
                quitAsked = -1;
                shutDown = true;
#if UNITY_EDITOR
                // Leaving Play mode: Application.Quit does nothing in the Editor.
                UnityEditor.EditorApplication.isPlaying = false;
#else
                Application.Quit();
#endif
                return;
            }
            if (Time.realtimeSinceStartup < nextReachabilityCheck) return;
            nextReachabilityCheck = Time.realtimeSinceStartup + 2f;
            var now = Application.internetReachability;
            if (reachability == NetworkReachability.NotReachable && now != NetworkReachability.NotReachable) client.Online();
            reachability = now;
        }

        /// <summary>The frame being shown, as a JPEG: taken at the frame's end, once everything is drawn.</summary>
        internal Task<byte[]> CaptureFrame(int quality)
        {
            var done = new TaskCompletionSource<byte[]>();
            StartCoroutine(Capture(done, quality));
            return done.Task;
        }

        static IEnumerator Capture(TaskCompletionSource<byte[]> done, int quality)
        {
            yield return new WaitForEndOfFrame();
            Texture2D? frame = null;
            try
            {
                frame = ScreenCapture.CaptureScreenshotAsTexture();
                done.TrySetResult(frame.EncodeToJPG(quality));
            }
            catch (Exception e)
            {
                done.TrySetException(e);
            }
            finally
            {
                if (frame != null) Destroy(frame);
            }
        }

        static IEnumerator TakeShot(Shot shot)
        {
            yield return new WaitForEndOfFrame();
            if (SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.Null)
            {
                shot.Done.TrySetResult(null);
                yield break;
            }
            RenderTexture? small = null;
            Texture2D? picture = null;
            byte[]? jpeg = null;
            Exception? failure = null;
            try
            {
                small = Shrunk(shot.Edge);
                if (!SystemInfo.supportsAsyncGPUReadback) jpeg = Encode(ref picture, small, shot.Quality);
            }
            catch (Exception e) { failure = e; }
            if (failure == null && jpeg == null && small != null)
            {
                // The GPU copies the small picture back while the game goes on drawing: the frames that pass are not held up for it.
                var request = AsyncGPUReadback.Request(small, 0, TextureFormat.RGBA32);
                while (!request.done) yield return null;
                try
                {
                    if (request.hasError) jpeg = Encode(ref picture, small, shot.Quality);
                    else
                    {
                        picture = new Texture2D(small.width, small.height, TextureFormat.RGBA32, false);
                        picture.LoadRawTextureData(request.GetData<byte>());
                        picture.Apply(false);
                        jpeg = picture.EncodeToJPG(shot.Quality);
                    }
                }
                catch (Exception e) { failure = e; }
            }
            if (small != null) RenderTexture.ReleaseTemporary(small);
            if (picture != null) Destroy(picture);
            if (failure != null) shot.Done.TrySetException(failure);
            else shot.Done.TrySetResult(jpeg);
        }

        /// <summary>
        /// The shown frame copied on the GPU into a texture whose longest side is at most `edge` (the engine's capture goes into a temporary full-size
        /// texture and is scaled down from it). The caller releases the result.
        /// </summary>
        static RenderTexture Shrunk(int edge)
        {
            var width = Screen.width;
            var height = Screen.height;
            var scale = Math.Min(1.0, (double)edge / Math.Max(width, height));
            var small = RenderTexture.GetTemporary(Math.Max(1, (int)Math.Round(width * scale)), Math.Max(1, (int)Math.Round(height * scale)), 0, RenderTextureFormat.ARGB32);
            var full = RenderTexture.GetTemporary(width, height, 0, RenderTextureFormat.ARGB32);
            try
            {
                ScreenCapture.CaptureScreenshotIntoRenderTexture(full);
                // Where textures start at the top, the capture is upside down.
                if (SystemInfo.graphicsUVStartsAtTop) Graphics.Blit(full, small, new Vector2(1, -1), new Vector2(0, 1));
                else Graphics.Blit(full, small);
            }
            catch (Exception)
            {
                RenderTexture.ReleaseTemporary(small);
                throw;
            }
            finally
            {
                RenderTexture.ReleaseTemporary(full);
            }
            return small;
        }

        /// <summary>Where the GPU cannot give a texture back without a stop, or an asynchronous read failed: the small texture is read at once (a small one only).</summary>
        static byte[] Encode(ref Texture2D? picture, RenderTexture small, int quality)
        {
            var previous = RenderTexture.active;
            try
            {
                RenderTexture.active = small;
                picture = new Texture2D(small.width, small.height, TextureFormat.RGB24, false);
                picture.ReadPixels(new Rect(0, 0, small.width, small.height), 0, 0);
                picture.Apply(false);
                return picture.EncodeToJPG(quality);
            }
            finally
            {
                RenderTexture.active = previous;
            }
        }

        /// <summary>The first quit request starts the shutdown and waits for it (at most two seconds); the next one goes through.</summary>
        bool WantsToQuit()
        {
            if (shutDown || client == null) return true;
            if (quitAsked < 0)
            {
                quitAsked = Time.realtimeSinceStartup;
                _ = Shutdown();
            }
            return false;
        }

        async Task Shutdown()
        {
            try { await client!.ShutdownAsync(); }
            catch (Exception) { /* quitting anyway */ }
            shutDown = true;
        }

        /// <summary>Called by the iOS plugin (UnitySendMessage) with the address the sign-in came back to, or `error:<reason>`.</summary>
        [Preserve]
        public void OnAuthSession(string result) => MobileSignIn.Finish(result);
    }
}
