#nullable enable
using System;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;

namespace Krtuworks
{
    /// <summary>
    /// How far a secret store is shared: the identity lock (the section that makes the device key, spends a refresh token or completes a sign-in) is taken in
    /// this process first, then through the scope of the store, so a second copy of the game on the same store waits instead of racing. A store names its
    /// scope itself (<see cref="IProcessScoped"/>): a platform where the system runs one instance declares <see cref="Single"/>, a desktop shares a folder of files
    /// (<see cref="SharedFolder"/>), a browser build shares the page's origin (its own scope). A store that names none is read as <see cref="Single"/>.
    /// </summary>
    public abstract class ProcessScope
    {
        /// <summary>The longest a lock is waited for: more than a call that holds it (a token request) may take, so only a stuck holder runs it out.</summary>
        public static readonly TimeSpan DefaultWait = TimeSpan.FromSeconds(90);

        /// <summary>One instance of the game runs against the store: nothing but the lock inside this process is needed.</summary>
        public static ProcessScope Single { get; } = new SingleProcessScope();

        /// <summary>The scope <paramref name="store"/> names, or <see cref="Single"/> when it names none.</summary>
        internal static ProcessScope Of(IKrtuStore store) => (store as IProcessScoped)?.ProcessScope ?? Single;

        /// <summary>Every process that uses `directory` waits for the same lock files (a real lock of the operating system, released when its holder ends).</summary>
        public static ProcessScope SharedFolder(string directory, TimeSpan? wait = null) => new FileLockScope(directory, wait ?? DefaultWait);

        /// <summary>The lock `name` in every process that shares the store; fails with <see cref="NotTaken"/> when it is not free in time. Dispose to release.</summary>
        public abstract Task<IDisposable> TakeAsync(string name);

        /// <summary>The error of a lock that was not free in time (or could not be asked for): the step it guarded did not run.</summary>
        public static KrtuworksException NotTaken(string name, TimeSpan waited, Exception? cause = null) =>
            new KrtuworksException("secret_storage_unavailable", $"Another copy of the game holds the identity lock of this device ({name}, waited {(int)waited.TotalSeconds} s). Try again.", inner: cause);

        sealed class SingleProcessScope : ProcessScope
        {
            public override Task<IDisposable> TakeAsync(string name) => Task.FromResult<IDisposable>(Free.Instance);
        }

        sealed class Free : IDisposable
        {
            internal static readonly Free Instance = new Free();
            public void Dispose() { }
        }

        sealed class FileLockScope : ProcessScope
        {
            const int PollMs = 25;

            readonly string directory;
            readonly TimeSpan wait;

            internal FileLockScope(string directory, TimeSpan wait)
            {
                this.directory = directory;
                this.wait = wait;
            }

            static string FileName(string name)
            {
                using var sha = SHA256.Create();
                return Internal.Ids.Base64Url(sha.ComputeHash(Encoding.UTF8.GetBytes(name))) + ".lock";
            }

            public override async Task<IDisposable> TakeAsync(string name)
            {
                var path = Path.Combine(directory, FileName(name));
                var waited = Stopwatch.StartNew();
                Exception? last;
                while (true)
                {
                    FileStream? file = null;
                    try
                    {
                        Directory.CreateDirectory(directory);
                        var existed = File.Exists(path);
                        file = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
                        if (!existed) Internal.Native.ChmodIfUnix(path, 0x180);
                        // A byte-range lock is the operating system's own lock across processes on all three desktops (LockFileEx; fcntl on macOS and Linux).
                        file.Lock(0, 1);
                        return new Held(file);
                    }
                    catch (IOException e)
                    {
                        file?.Dispose();
                        last = e;
                    }
                    catch (UnauthorizedAccessException e)
                    {
                        file?.Dispose();
                        throw NotTaken(name, waited.Elapsed, e);
                    }
                    if (waited.Elapsed >= wait) throw NotTaken(name, waited.Elapsed, last);
                    await Task.Delay(PollMs);
                }
            }

            sealed class Held : IDisposable
            {
                readonly FileStream file;

                internal Held(FileStream file) => this.file = file;

                public void Dispose() => file.Dispose();
            }
        }
    }

    /// <summary>What a secret store says about the processes that share it: the scope of its identity lock. Every store of the SDK names one; a custom store that does not is read as <see cref="ProcessScope.Single"/>.</summary>
    public interface IProcessScoped
    {
        ProcessScope ProcessScope { get; }
    }
}
