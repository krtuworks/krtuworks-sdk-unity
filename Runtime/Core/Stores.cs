#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;

namespace Krtuworks
{
    /// <summary>
    /// The store as files: one file per key in `directory`, written to a temporary file first and moved into place,
    /// so a crash leaves the old value or the new, never half. A key's file is named by the key (base64url) while
    /// that name is short; a long key (a Windows path passes 260 characters under a long user, company and game name)
    /// gets a name made of its hash, and the key itself is kept in a small file beside it so the keys can be listed.
    /// </summary>
    public class FileStore : IKrtuStore, IProcessScoped
    {
        /// <summary>The longest base64url name a key keeps; a longer key is stored under its hash.</summary>
        internal const int MaxPlainName = 100;
        const string PlainEnding = ".v";
        const string HashedEnding = ".long";
        const string KeyEnding = ".key";

        readonly string directory;
        readonly bool offThread;

        /// <param name="offThread">Reads and writes on the thread pool (false where there are no threads: WebGL).</param>
        /// <param name="scope">Who shares these files: the sections that read a record and write it back are held in every such process. <see cref="ProcessScope.SharedFolder"/> where the player can start the game twice, <see cref="ProcessScope.Single"/> (the default) where one instance runs.</param>
        public FileStore(string directory, bool offThread = true, ProcessScope? scope = null)
        {
            this.directory = directory;
            this.offThread = offThread;
            ProcessScope = scope ?? ProcessScope.Single;
            Directory.CreateDirectory(directory);
            Internal.Native.ChmodIfUnix(directory, 0x1C0);
        }

        public ProcessScope ProcessScope { get; }

        static bool IsLong(string key) => Internal.Ids.Base64Url(key).Length > MaxPlainName;

        /// <summary>The name a key had before long keys were hashed (files written by an older SDK stay readable under it).</summary>
        string PlainPath(string key) => Path.Combine(directory, Internal.Ids.Base64Url(key) + PlainEnding);

        string HashedName(string key)
        {
            using var sha = SHA256.Create();
            return Internal.Ids.Base64Url(sha.ComputeHash(Encoding.UTF8.GetBytes(key)));
        }

        /// <summary>Where the value of `key` is written.</summary>
        protected string PathOf(string key) => IsLong(key) ? Path.Combine(directory, HashedName(key) + HashedEnding) : PlainPath(key);

        /// <summary>Where the value of `key` is read: its own file, or, for a long key, the file an older SDK wrote.</summary>
        protected string ReadPathOf(string key)
        {
            var path = PathOf(key);
            return !File.Exists(path) && IsLong(key) && File.Exists(PlainPath(key)) ? PlainPath(key) : path;
        }

        Task<T> Run<T>(Func<T> work) => offThread ? Task.Run(work) : Task.FromResult(work());

        Task Run(Action work)
        {
            if (offThread) return Task.Run(work);
            work();
            return Task.CompletedTask;
        }

        public Task<string?> GetAsync(string key) => Run(() => Read(key));

        public Task SetAsync(string key, string value) => Run(() => Write(key, value));

        public Task DeleteAsync(string key) => Run(() =>
        {
            File.Delete(PathOf(key));
            if (!IsLong(key)) return;
            File.Delete(Path.Combine(directory, HashedName(key) + KeyEnding));
            File.Delete(PlainPath(key));
        });

        public Task<IReadOnlyList<string>> KeysAsync(string prefix) => Run<IReadOnlyList<string>>(() =>
        {
            var keys = new List<string>();
            foreach (var file in Directory.GetFiles(directory, "*" + PlainEnding))
            {
                try { keys.Add(Encoding.UTF8.GetString(Internal.Ids.FromBase64Url(Path.GetFileNameWithoutExtension(file)))); }
                catch (FormatException) { }
            }
            foreach (var file in Directory.GetFiles(directory, "*" + KeyEnding))
            {
                // The key's own file counts only with its value beside it (a write cut short leaves the key alone).
                if (!File.Exists(Path.ChangeExtension(file, HashedEnding))) continue;
                try { keys.Add(File.ReadAllText(file, Encoding.UTF8)); }
                catch (IOException) { }
            }
            return keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).Distinct(StringComparer.Ordinal).ToList();
        });

        /// <summary>The stored text of `key`, or null.</summary>
        protected virtual string? Read(string key)
        {
            var path = ReadPathOf(key);
            return File.Exists(path) ? File.ReadAllText(path, Encoding.UTF8) : null;
        }

        protected virtual void Write(string key, string value) => WriteBytes(key, Encoding.UTF8.GetBytes(value));

        /// <summary>The value's file, written whole (this user's only on Unix); a long key's own file goes first, so a listed key always has its value.</summary>
        protected void WriteBytes(string key, byte[] bytes)
        {
            if (IsLong(key))
            {
                var keyFile = Path.Combine(directory, HashedName(key) + KeyEnding);
                if (!File.Exists(keyFile)) Internal.AtomicFile.Write(keyFile, Encoding.UTF8.GetBytes(key), 0x180);
            }
            Internal.AtomicFile.Write(PathOf(key), bytes, 0x180);
            // The file an older SDK left under the long name is replaced by the new one.
            if (IsLong(key) && File.Exists(PlainPath(key))) File.Delete(PlainPath(key));
        }
    }

    /// <summary>Where the 32-byte key that seals the secret files lives (the platform's own secret storage).</summary>
    public interface IMasterKey
    {
        /// <summary>The key, made and kept on the first call; null when the platform's storage is not available.</summary>
        byte[]? GetOrCreate();
    }

    /// <summary>
    /// The secrets (tokens, the device key) as sealed files: AES-256-CBC, then HMAC-SHA256 over the key name,
    /// the IV and the ciphertext (a file moved to another key or another device does not open). The sealing
    /// key comes from the platform (<see cref="IMasterKey"/>). A file sealed with another key (another
    /// device's, restored from a backup without its key) is deleted and reads as missing: the SDK starts
    /// over, as a new device. When the platform does not give the key right now, nothing is
    /// deleted: reads are empty and writes refused until it does.
    /// </summary>
    public sealed class SealedFileStore : FileStore, ISecretStore
    {
        readonly IMasterKey master;
        readonly object keyGate = new object();
        byte[]? encKey;
        byte[]? macKey;

        /// <param name="scope">Who shares these files: <see cref="ProcessScope.SharedFolder"/> where the player can start the game twice, <see cref="ProcessScope.Single"/> where the system runs one instance. It is named, never assumed.</param>
        public SealedFileStore(string directory, IMasterKey master, ProcessScope scope, bool offThread = true) : base(directory, offThread, scope)
        {
            this.master = master;
        }

        /// <summary>Both keys are made together under one lock: a read on another thread never finds one without the other.</summary>
        bool Keys()
        {
            lock (keyGate)
            {
                if (encKey != null && macKey != null) return true;
                var key = master.GetOrCreate();
                if (key == null || key.Length != 32) return false;
                using var hmac = new HMACSHA256(key);
                macKey = hmac.ComputeHash(Encoding.ASCII.GetBytes("krtuworks-sealed-file:mac"));
                encKey = hmac.ComputeHash(Encoding.ASCII.GetBytes("krtuworks-sealed-file:enc"));
                return true;
            }
        }

        byte[] Tag(string key, byte[] iv, byte[] ciphertext)
        {
            using var hmac = new HMACSHA256(macKey!);
            var name = Encoding.UTF8.GetBytes(key);
            var input = new byte[4 + name.Length + iv.Length + ciphertext.Length];
            BitConverter.GetBytes(name.Length).CopyTo(input, 0);
            name.CopyTo(input, 4);
            iv.CopyTo(input, 4 + name.Length);
            ciphertext.CopyTo(input, 4 + name.Length + iv.Length);
            return hmac.ComputeHash(input);
        }

        protected override void Write(string key, string value)
        {
            if (!Keys()) throw new KrtuworksException("secret_storage_unavailable", "The platform's secret storage is not available.");
            using var aes = Aes.Create();
            aes.Key = encKey!;
            aes.GenerateIV();
            aes.Mode = CipherMode.CBC;
            aes.Padding = PaddingMode.PKCS7;
            byte[] ciphertext;
            using (var encryptor = aes.CreateEncryptor())
            {
                var plain = Encoding.UTF8.GetBytes(value);
                ciphertext = encryptor.TransformFinalBlock(plain, 0, plain.Length);
            }
            var tag = Tag(key, aes.IV, ciphertext);
            WriteBytes(key, aes.IV.Concat(ciphertext).Concat(tag).ToArray());
        }

        protected override string? Read(string key)
        {
            var path = ReadPathOf(key);
            if (!File.Exists(path)) return null;
            // The platform's storage not answering now (a locked Keychain) is not a reason to lose the secret.
            if (!Keys()) return null;
            var sealedBytes = File.ReadAllBytes(path);
            if (sealedBytes.Length < 16 + 16 + 32)
            {
                File.Delete(path);
                return null;
            }
            var iv = sealedBytes.Take(16).ToArray();
            var ciphertext = sealedBytes.Skip(16).Take(sealedBytes.Length - 48).ToArray();
            var tag = sealedBytes.Skip(sealedBytes.Length - 32).ToArray();
            if (!Internal.Ids.FixedTimeEquals(Tag(key, iv, ciphertext), tag))
            {
                File.Delete(path);
                return null;
            }
            using var aes = Aes.Create();
            aes.Key = encKey!;
            aes.IV = iv;
            aes.Mode = CipherMode.CBC;
            aes.Padding = PaddingMode.PKCS7;
            using var decryptor = aes.CreateDecryptor();
            return Encoding.UTF8.GetString(decryptor.TransformFinalBlock(ciphertext, 0, ciphertext.Length));
        }
    }
}
