#if KRTU_PROCESS_HELPER
#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Krtuworks.Internal;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Krtuworks.Tests
{
    /// <summary>
    /// The other copy of the game for the tests that need a real second process: the test project's own program started with `helper &lt;scenario&gt; &lt;root&gt; &lt;name&gt;`.
    /// Every copy shares one folder: the secret files, the store, and the state of a stand-in server (known keys, spent refresh tokens, a log of what it granted).
    /// </summary>
    internal static class CrossProcessHelper
    {
        internal const string Terms = "TERMS:v1 PRIVACY:v2";
        internal const string Prefix = "krtu:buried.test.native:";

        internal sealed class FixedMaster : IMasterKey
        {
            public byte[]? GetOrCreate() => Enumerable.Range(0, 32).Select(i => (byte)(i * 7 + 1)).ToArray();
        }

        // ── The copy that runs ──────────────────────────────────────────────

        /// <summary>A secret store that is slow to answer once: the first read of the device key returns what it found, then waits (a copy that read the empty slot and was held up).</summary>
        sealed class SlowKeyRead : ISecretStore, IProcessScoped
        {
            readonly SealedFileStore inner;
            int staleMs;

            internal SlowKeyRead(SealedFileStore inner, int staleMs)
            {
                this.inner = inner;
                this.staleMs = staleMs;
            }

            public ProcessScope ProcessScope => inner.ProcessScope;

            public async Task<string?> GetAsync(string key)
            {
                var value = await inner.GetAsync(key);
                if (key == Prefix + "deviceKey" && staleMs > 0)
                {
                    var wait = staleMs;
                    staleMs = 0;
                    await Task.Delay(wait);
                }
                return value;
            }

            public Task SetAsync(string key, string value) => inner.SetAsync(key, value);

            public Task DeleteAsync(string key) => inner.DeleteAsync(key);

            public Task<IReadOnlyList<string>> KeysAsync(string prefix) => inner.KeysAsync(prefix);
        }

        /// <summary>A store whose read of the erasure note is slow (a copy that read the list and was held up before it wrote).</summary>
        sealed class SlowNoteRead : IKrtuStore
        {
            readonly IKrtuStore inner;
            readonly int ms;

            internal SlowNoteRead(IKrtuStore inner, int ms)
            {
                this.inner = inner;
                this.ms = ms;
            }

            public async Task<string?> GetAsync(string key)
            {
                var value = await inner.GetAsync(key);
                if (key == Prefix + "erasing" && ms > 0) await Task.Delay(ms);
                return value;
            }

            public Task SetAsync(string key, string value) => inner.SetAsync(key, value);

            public Task DeleteAsync(string key) => inner.DeleteAsync(key);

            public Task<IReadOnlyList<string>> KeysAsync(string prefix) => inner.KeysAsync(prefix);
        }

        /// <summary>What an account leaves in the shared store: the keys <c>data:&lt;owner&gt;:...</c>. A copy told to <c>--die-after-note</c> ends here, after the note is written and before any key is removed.</summary>
        sealed class DataPart : PlayerData
        {
            readonly IKrtuStore store;
            readonly bool die;

            internal DataPart(IKrtuStore store, bool die)
            {
                this.store = store;
                this.die = die;
            }

            internal override async Task DeleteAsync(string owner)
            {
                if (die)
                {
                    Console.Out.WriteLine("RESULT {\"died\":true}");
                    Console.Out.Flush();
                    Environment.Exit(0);
                }
                foreach (var key in await store.KeysAsync($"data:{owner}:")) await store.DeleteAsync(key);
            }
        }

        /// <summary>A store whose every write is held up (a copy that was slow to write).</summary>
        sealed class SlowSet : IKrtuStore
        {
            readonly IKrtuStore inner;
            readonly int ms;

            internal SlowSet(IKrtuStore inner, int ms)
            {
                this.inner = inner;
                this.ms = ms;
            }

            public Task<string?> GetAsync(string key) => inner.GetAsync(key);

            public async Task SetAsync(string key, string value)
            {
                await Task.Delay(ms);
                await inner.SetAsync(key, value);
            }

            public Task DeleteAsync(string key) => inner.DeleteAsync(key);

            public Task<IReadOnlyList<string>> KeysAsync(string prefix) => inner.KeysAsync(prefix);
        }

        internal static string SecretsOf(string root) => Path.Combine(root, "secrets");

        internal static SealedFileStore SecretsFor(string root, bool shared) => new SealedFileStore(SecretsOf(root), new FixedMaster(), shared ? ProcessScope.SharedFolder(SecretsOf(root)) : ProcessScope.Single);

        static void Append(string root, string line)
        {
            using var log = new FileStream(Path.Combine(root, "server.log"), FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            var bytes = Encoding.UTF8.GetBytes(line + "\n");
            log.Write(bytes, 0, bytes.Length);
        }

        /// <summary>True for the one caller that made `marker` (the files of all copies are the server's memory).</summary>
        static bool Made(string root, string marker)
        {
            Directory.CreateDirectory(Path.Combine(root, "server"));
            try
            {
                using var file = new FileStream(Path.Combine(root, "server", marker), FileMode.CreateNew, FileAccess.Write, FileShare.None);
                return true;
            }
            catch (IOException)
            {
                return false;
            }
        }

        static string Name(string text) => Ids.Base64Url(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

        /// <summary>The guest of a key is named by its thumbprint; its refresh tokens carry that name, so a refresh answers for the same guest.</summary>
        static JObject Tokens(string guest)
        {
            var answer = FakeServer.TokenAnswer("pw_" + guest);
            answer["refresh_token"] = $"rt.{guest}.{Guid.NewGuid():N}";
            // Copies count their tokens apart: a token of its own, so two copies never make the same one in one second.
            answer["access_token"] = FakeServer.FakeJwt(new JObject { ["sub"] = "pw_" + guest, ["aud"] = "devapi", ["exp"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 600, ["scope"] = "app:player", ["jti"] = Guid.NewGuid().ToString("N") });
            return answer;
        }

        static FakeServer Server(string root, int holdMs)
        {
            var server = new FakeServer();
            server.On("POST", "/oidc/device-key/challenge", _ => FakeServer.Ok(new JObject { ["nonce"] = Guid.NewGuid().ToString("N").PadRight(43, 'x'), ["expires_in"] = 60 }));
            server.OnAsync("POST", "/oidc/token", async call =>
            {
                var grant = call.Field("grant_type");
                if (grant == Identity.DeviceKeyGrant)
                {
                    var (_, payload, ok) = FakeServer.VerifyProof(call.Field("assertion")!);
                    if (!ok) return FakeServer.OAuthError("invalid_grant", "The device key proof was refused: signature.");
                    var thumbprint = (string)payload["key_thumbprint"]!;
                    var created = Made(root, "known-" + Name(thumbprint));
                    if (created && call.Field("birth_date") == null) return FakeServer.OAuthError("invalid_birth_date", "Enter a valid date of birth.");
                    Append(root, $"grant {thumbprint} created={created}");
                    await Task.Delay(holdMs);
                    var answer = Tokens(thumbprint.Substring(0, 20));
                    answer["created"] = created;
                    return FakeServer.Ok(answer);
                }
                if (grant == "refresh_token")
                {
                    var token = call.Field("refresh_token")!;
                    if (!Made(root, "spent-" + Name(token)))
                    {
                        Append(root, "replay " + token);
                        return FakeServer.OAuthError("invalid_grant", "grant request is invalid");
                    }
                    Append(root, "refresh " + token);
                    await Task.Delay(holdMs);
                    return FakeServer.Ok(Tokens(token.Split('.')[1]));
                }
                return FakeServer.OAuthError("unsupported_grant_type", "");
            });
            return server;
        }

        static async Task WaitForGoAsync(string root, string name)
        {
            File.WriteAllText(Path.Combine(root, "ready-" + name), "");
            var until = DateTime.UtcNow.AddSeconds(30);
            while (!File.Exists(Path.Combine(root, "go")))
            {
                if (DateTime.UtcNow > until) throw new TimeoutException("the test never gave the start");
                await Task.Delay(2);
            }
        }

        /// <summary>The SDK's own parts on the store in the shared folder (its scope is the folder's, or one process's with <c>--single</c>).</summary>
        static (Resolved Options, FileStore Store, Api Api, Clock Clock) Rig(string root, bool shared)
        {
            var scope = shared ? ProcessScope.SharedFolder(SecretsOf(root)) : ProcessScope.Single;
            var kept = new FileStore(Path.Combine(root, "store"), offThread: true, scope);
            var secrets = SecretsFor(root, shared);
            var server = Server(root, 0);
            var options = Resolved.From(server.Options(null, null, o => { o.Store = kept; o.Secrets = secrets; }));
            var clock = new Clock();
            return (options, kept, new Api(options, new Identity(options, kept, secrets, server, clock, null), server, clock), clock);
        }

        /// <summary>`helper &lt;scenario&gt; &lt;root&gt; &lt;name&gt; [--alone] [--single] [--stale-key-read=ms] [--hold-ms=ms]`; answers with one `RESULT {json}` line.</summary>
        internal static async Task<int> RunAsync(string[] args)
        {
            var scenario = args[1];
            var root = args[2];
            var name = args[3];
            var flags = args.Skip(4).ToList();
            int Number(string flag, int otherwise) => flags.Where(f => f.StartsWith(flag + "=")).Select(f => int.Parse(f.Substring(flag.Length + 1))).DefaultIfEmpty(otherwise).First();
            var shared = !flags.Contains("--single");
            if (scenario == "hold")
            {
                // Holds the identity lock (or --lock=<name>) until told (a line on standard input) or killed: the copy that is stuck, or that crashes.
                var lockName = flags.Where(f => f.StartsWith("--lock=")).Select(f => f.Substring("--lock=".Length)).DefaultIfEmpty(Prefix + "identity").First();
                using var held = await ProcessScope.SharedFolder(SecretsOf(root)).TakeAsync(lockName);
                Console.Out.WriteLine("RESULT {\"held\":true}");
                Console.Out.Flush();
                Console.In.ReadLine();
                return 0;
            }
            if (scenario == "erase")
            {
                // Erases the account of --subject=<s> the way the client does: the note first, then the data, then the note is taken off. With --finish-left it finishes what the note names.
                var sharedSecrets = SecretsFor(root, shared);
                var slowStore = new SlowNoteRead(new FileStore(Path.Combine(root, "store"), offThread: true), Number("--slow-note-read", 0));
                var erasure = new OwnerErasure(slowStore, "buried.test.native", ProcessScope.Of(sharedSecrets), _ => Task.FromResult(true),
                    new List<PlayerData> { new DataPart(slowStore, flags.Contains("--die-after-note")) }, () => null, _ => Task.FromResult(true));
                if (!flags.Contains("--alone")) await WaitForGoAsync(root, name);
                if (flags.Contains("--finish-left")) await erasure.FinishLeftAsync();
                else await erasure.EraseAsync(flags.First(f => f.StartsWith("--subject=")).Substring("--subject=".Length));
                Console.Out.WriteLine("RESULT {\"done\":true}");
                return 0;
            }
            if (scenario == "fence-race")
            {
                // Two copies on one store: one erases the account of --subject (--role=fence, after --after-ms), the other writes --subject's queue and --other's through a slow store (--role=held).
                var erased = new ErasedOwners("buried.test.native");
                var plain = new FileStore(Path.Combine(root, "store"), offThread: true);
                var fenced = erased.Guard(flags.Contains("--role=held") ? new SlowSet(plain, Number("--hold-ms", 0)) : plain);
                var erasedSubject = flags.First(f => f.StartsWith("--subject=")).Substring("--subject=".Length);
                await WaitForGoAsync(root, name);
                if (flags.Contains("--role=fence"))
                {
                    await Task.Delay(Number("--after-ms", 0));
                    await erased.FenceAsync(erasedSubject);
                }
                else
                {
                    var other = flags.First(f => f.StartsWith("--other=")).Substring("--other=".Length);
                    await Task.WhenAll(fenced.SetAsync($"{Prefix}events:{erasedSubject}", "{}"), fenced.SetAsync($"{Prefix}events:{other}", "{}"));
                }
                Console.Out.WriteLine("RESULT {\"done\":true}");
                return 0;
            }
            if (scenario == "add")
            {
                // Adds --count items to the queue of --kind (progress: one unlock each; events: one event each, written at once) on a store shared with the other copy, or only counts what is waiting.
                var (queueOpts, kept, api, clock) = Rig(root, shared);
                string? NoOne() => null;
                var kind = flags.First(f => f.StartsWith("--kind=")).Substring("--kind=".Length);
                var progress = new ProgressQueue(queueOpts, kept, api, NoOne);
                var events = new EventQueue(queueOpts, kept, clock, api, NoOne);
                if (flags.Contains("--count-only"))
                {
                    var waiting = kind == "progress" ? await progress.WaitingAsync(PlayerData.Anonymous) : await events.SizeAsync(PlayerData.Anonymous);
                    Console.Out.WriteLine("RESULT " + new JObject { ["waiting"] = waiting }.ToString(Formatting.None));
                    return 0;
                }
                if (!flags.Contains("--alone")) await WaitForGoAsync(root, name);
                for (var i = 0; i < Number("--count", 20); i++)
                {
                    if (kind == "progress") await progress.UnlockAsync($"{name}_{i}");
                    else
                    {
                        events.Add("screen_view", null, null, null, null);
                        await events.PersistAsync();
                    }
                }
                Console.Out.WriteLine("RESULT {\"done\":true}");
                return 0;
            }
            if (scenario == "gate")
            {
                // Changes a record the SDK reads and writes back --count times on a store shared with the other copy, or only reads what the changes add up to
                //: ledger = one banner impression each on one line; records = one step each on one purchase record.
                var (gateOpts, kept, _, _) = Rig(root, shared);
                var kind = flags.First(f => f.StartsWith("--kind=")).Substring("--kind=".Length);
                var ledger = new AdsBannerLedger(gateOpts, kept, null!, () => null, System.Threading.CancellationToken.None);
                var records = new EconomyRecords(gateOpts, kept);
                const string player = "pw_gate";
                if (flags.Contains("--seed")) await records.WriteAsync(player, "r1", new JObject { ["steps"] = 0 });
                if (flags.Contains("--total"))
                {
                    var total = kind == "ledger"
                        ? JArray.Parse((await kept.GetAsync(Prefix + "ads:banner")) ?? "[]").Sum(l => (int)l["count"]!)
                        : (int)(await records.AllAsync(player))["r1"]!["steps"]!;
                    Console.Out.WriteLine("RESULT " + new JObject { ["total"] = total }.ToString(Formatting.None));
                    return 0;
                }
                if (!flags.Contains("--alone")) await WaitForGoAsync(root, name);
                for (var i = 0; i < Number("--count", 20); i++)
                {
                    if (kind == "ledger") await ledger.AddAsync(player, "session", "strip", 1);
                    else await records.UpdateAsync(player, "r1", r => r["steps"] = (int)r["steps"]! + 1);
                }
                Console.Out.WriteLine("RESULT {\"done\":true}");
                return 0;
            }
            var secrets = new SlowKeyRead(SecretsFor(root, shared), Number("--stale-key-read", 0));
            var store = new FileStore(Path.Combine(root, "store"), offThread: true);
            var server = Server(root, Number("--hold-ms", 300));
            var options = server.Options(null, null, o => { o.Store = store; o.Secrets = secrets; });
            var identity = new Identity(Resolved.From(options), store, secrets, server, new Clock(), null);
            await identity.LoadAsync();
            if (!flags.Contains("--alone")) await WaitForGoAsync(root, name);
            if (scenario == "first-launch") await identity.SignInAsGuestAsync("2000-01-01", Terms, false);
            else if (scenario == "refresh") await identity.CredentialsAsync(true);
            else throw new ArgumentException("no scenario " + scenario);
            var (access, subject) = await identity.CredentialsAsync(false);
            Console.Out.WriteLine("RESULT " + new JObject { ["subject"] = subject, ["access"] = access }.ToString(Formatting.None));
            return 0;
        }

        // ── The test that starts the copies ─────────────────────────────────

        internal sealed class Copy
        {
            internal Process Process = null!;
            internal string Name = "";
            internal Task<string> Output = null!;
            internal string Error = "";
            /// <summary>Set when the copy has printed its answer (a copy that holds the lock prints it once the lock is its).</summary>
            internal readonly TaskCompletionSource<bool> Answered = new TaskCompletionSource<bool>();

            internal async Task<JObject> ResultAsync()
            {
                await Task.WhenAny(Process.WaitForExitAsync(), Task.Delay(TimeSpan.FromSeconds(120)));
                if (!Process.HasExited) { Process.Kill(true); throw new TimeoutException($"{Name} did not end"); }
                var output = await Output;
                var line = output.Split('\n').FirstOrDefault(l => l.StartsWith("RESULT "));
                if (Process.ExitCode != 0 || line == null) throw new InvalidOperationException($"{Name} ended with {Process.ExitCode}: {output} {Error}");
                return JObject.Parse(line.Substring(7));
            }
        }

        internal static Copy Start(string root, string scenario, string name, params string[] flags)
        {
            var info = new ProcessStartInfo(Environment.ProcessPath!)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
                UseShellExecute = false,
            };
            info.ArgumentList.Add(typeof(CrossProcessHelper).Assembly.Location);
            foreach (var part in new[] { "helper", scenario, root, name }.Concat(flags)) info.ArgumentList.Add(part);
            var copy = new Copy { Name = name, Process = Process.Start(info)! };
            copy.Output = Task.Run(async () =>
            {
                var all = new StringBuilder();
                string? line;
                while ((line = await copy.Process.StandardOutput.ReadLineAsync()) != null)
                {
                    all.AppendLine(line);
                    if (line.StartsWith("RESULT ")) copy.Answered.TrySetResult(true);
                }
                return all.ToString();
            });
            _ = Task.Run(async () => copy.Error = await copy.Process.StandardError.ReadToEndAsync());
            return copy;
        }

        /// <summary>Starts both copies, waits until both stand ready, then gives the start to both at once.</summary>
        internal static async Task<JObject[]> RunTogetherAsync(string root, string scenario, string[] firstFlags, string[] secondFlags)
        {
            var first = Start(root, scenario, "one", firstFlags);
            var second = Start(root, scenario, "two", secondFlags);
            var until = DateTime.UtcNow.AddSeconds(60);
            while (!File.Exists(Path.Combine(root, "ready-one")) || !File.Exists(Path.Combine(root, "ready-two")))
            {
                if (DateTime.UtcNow > until) throw new TimeoutException("a copy never stood ready");
                await Task.Delay(5);
            }
            File.WriteAllText(Path.Combine(root, "go"), "");
            return new[] { await first.ResultAsync(), await second.ResultAsync() };
        }

        internal static async Task<JObject> RunAloneAsync(string root, string scenario, string name, params string[] flags) =>
            await Start(root, scenario, name, flags.Concat(new[] { "--alone" }).ToArray()).ResultAsync();

        internal static string[] Log(string root) => File.Exists(Path.Combine(root, "server.log")) ? File.ReadAllLines(Path.Combine(root, "server.log")) : Array.Empty<string>();

        internal static async Task<T?> StoredAsync<T>(string root, string key) where T : class => await Json.Get<T>(SecretsFor(root, false), Prefix + key);

        internal static string NewRoot()
        {
            var root = Path.Combine(Path.GetTempPath(), "krtu-xproc-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            return root;
        }
    }
}
#endif
