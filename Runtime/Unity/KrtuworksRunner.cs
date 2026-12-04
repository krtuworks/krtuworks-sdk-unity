#nullable enable
using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;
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
            byte[]? picture = null;
            Exception? failure = null;
            try { picture = Render(shot.Edge, shot.Quality); }
            catch (Exception e) { failure = e; }
            if (failure != null) shot.Done.TrySetException(failure);
            else shot.Done.TrySetResult(picture);
        }

        /// <summary>The shown frame, scaled down on the GPU so that its longest side is at most `edge`; null where nothing is drawn (batch mode).</summary>
        static byte[]? Render(int edge, int quality)
        {
            if (SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.Null) return null;
            Texture2D? shot = null;
            Texture2D? small = null;
            RenderTexture? target = null;
            var previous = RenderTexture.active;
            try
            {
                shot = ScreenCapture.CaptureScreenshotAsTexture();
                var longest = Math.Max(shot.width, shot.height);
                if (longest <= edge) return shot.EncodeToJPG(quality);
                var scale = (double)edge / longest;
                var w = Math.Max(1, (int)Math.Round(shot.width * scale));
                var h = Math.Max(1, (int)Math.Round(shot.height * scale));
                target = RenderTexture.GetTemporary(w, h, 0);
                Graphics.Blit(shot, target);
                RenderTexture.active = target;
                small = new Texture2D(w, h, TextureFormat.RGB24, false);
                small.ReadPixels(new Rect(0, 0, w, h), 0, 0);
                small.Apply(false);
                return small.EncodeToJPG(quality);
            }
            finally
            {
                RenderTexture.active = previous;
                if (target != null) RenderTexture.ReleaseTemporary(target);
                if (shot != null) Destroy(shot);
                if (small != null) Destroy(small);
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
