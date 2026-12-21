#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Krtuworks.Internal;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace Krtuworks.Tests
{
    /// <summary>
    /// What a deleted guest leaves to clean up never reaches what belongs to a newer session (another guest another client made, or a newer token
    /// generation of the same player), and a deleted guest is told once however long its cleanup takes.
    /// </summary>
    public class GuestOwnedCleanupTests
    {
        const string Terms = "TERMS:v1 PRIVACY:v2";
        const string Prefix = "krtu:buried.test.native:";
        const string KeyName = Prefix + "deviceKey";
        const string MetaName = Prefix + "meta";
        const string TokensName = Prefix + "tokens";
        const string NoteName = Prefix + "erasing";

        /// <summary>A store that refuses the calls named by <see cref="Refuses"/>.</summary>
        sealed class FaultyStore : ISecretStore
        {
            internal readonly MemoryStore Inner = new MemoryStore();
            internal Func<string, string, bool> Refuses = (_, _) => false;
            /// <summary>A task a read of the key waits for after it has read the value, or null.</summary>
            internal Func<string, Task?> Hold = _ => null;

            void Check(string op, string key)
            {
                if (Refuses(op, key)) throw new InvalidOperationException("the store refused");
            }

            public async Task<string?> GetAsync(string key)
            {
                var value = await Inner.GetAsync(key);
                var gate = Hold(key);
                if (gate != null) await gate;
                return value;
            }
            public Task<IReadOnlyList<string>> KeysAsync(string prefix) => Inner.KeysAsync(prefix);

            public Task SetAsync(string key, string value)
            {
                Check("set", key);
                return Inner.SetAsync(key, value);
            }

            public Task DeleteAsync(string key)
            {
                Check("delete", key);
                return Inner.DeleteAsync(key);
            }
        }

        /// <summary>A server where every device key is its own guest (the first key is A, the next B, ...) and a guest can be deleted.</summary>
        sealed class World
        {
            internal readonly FakeServer Server = new FakeServer();
            internal readonly FaultyStore Store = new FaultyStore();
            internal readonly HashSet<string> Deleted = new HashSet<string>();
            internal readonly HashSet<string> Revoked = new HashSet<string>();
            internal readonly Dictionary<string, string> Guests = new Dictionary<string, string>();
            internal int Grants;
            internal bool Unavailable;
            internal bool TooYoung;
            readonly Dictionary<string, string> owners = new Dictionary<string, string>();
            int nonce;

            internal World()
            {
                Server.On("POST", "/oidc/device-key/challenge", _ => FakeServer.Ok(new JObject { ["nonce"] = $"n{++nonce}".PadRight(43, 'x'), ["expires_in"] = 60 }));
                Server.On("POST", "/oidc/token", call =>
                {
                    var grant = call.Field("grant_type");
                    if (grant == Identity.DeviceKeyGrant)
                    {
                        Grants++;
                        var (_, payload, _) = FakeServer.VerifyProof(call.Field("assertion")!);
                        var thumbprint = (string)payload["key_thumbprint"]!;
                        if (!Guests.TryGetValue(thumbprint, out var subject))
                        {
                            if (Unavailable) return new Reply { Status = 503, Json = new JObject { ["error"] = "temporarily_unavailable", ["error_description"] = "try later" } };
                            if (TooYoung) return FakeServer.OAuthError("too_young", "Too young.");
                            if (call.Field("birth_date") == null) return FakeServer.OAuthError("invalid_birth_date", "Enter a valid date of birth.");
                            subject = "pw_guest_" + new string((char)('a' + Guests.Count), 12);
                            Guests[thumbprint] = subject;
                        }
                        if (Deleted.Contains(subject)) return FakeServer.OAuthError("invalid_grant", "account_deleted");
                        if (Revoked.Contains(subject)) return FakeServer.OAuthError("invalid_grant", "device_key_revoked");
                        return Answer(subject);
                    }
                    if (grant == "refresh_token")
                    {
                        if (!owners.TryGetValue(call.Field("refresh_token") ?? "", out var subject) || Deleted.Contains(subject)) return FakeServer.OAuthError("invalid_grant", "grant request is invalid");
                        return Answer(subject);
                    }
                    return FakeServer.OAuthError("unsupported_grant_type", "");
                });
            }

            Reply Answer(string subject)
            {
                var answer = FakeServer.TokenAnswer(subject);
                owners[(string)answer["refresh_token"]!] = subject;
                return FakeServer.Ok(answer);
            }

            internal Identity Start()
            {
                var opts = Resolved.From(Server.Options(new MemoryStore()));
                return new Identity(opts, Store, Store, Server, new Clock(), null);
            }

            internal static List<IdentityChange> Hear(Identity identity)
            {
                var heard = new List<IdentityChange>();
                identity.Changed += heard.Add;
                return heard;
            }

            internal Task<StoredTokens?> Tokens() => Json.Get<StoredTokens>(Store, TokensName);
            internal Task<DeviceKey?> Key() => Json.Get<DeviceKey>(Store, KeyName);
        }

        static string Written(object? value) => value == null ? "none" : Json.Write(value);

        /// <summary>A guest A, deleted on the server, whose end the store takes except what <paramref name="refuses"/> names.</summary>
        static async Task<(World world, Identity first, string a)> DeletedGuest(Func<string, string, bool> refuses)
        {
            var w = new World();
            var first = w.Start();
            await first.SignInAsGuestAsync("2000-01-01", Terms, false);
            var a = first.Player!.Subject;
            w.Deleted.Add(a);
            w.Store.Refuses = refuses;
            var e = await AsyncAssert.ThrowsAsync<KrtuworksException>(() => first.AccessTokenAsync(true));
            Assert.That(e.Code, Is.EqualTo("account_deleted"), e.Message);
            return (w, first, a);
        }

        [Test]
        public async Task TheOwedCleanupOfADeletedGuestLeavesTheKeyAndTokensOfANewerGuestAnotherClientMade()
        {
            var (w, first, a) = await DeletedGuest((op, key) => op == "delete" && key == KeyName);
            Assert.That((await w.Key())?.Subject, Is.EqualTo(a), "the key delete was refused: the deleted guest's key is still there");
            w.Store.Refuses = (_, _) => false;

            var second = w.Start();
            var b = await second.SignInAsGuestAsync("2000-01-01", Terms, false);
            Assert.That(b.Subject, Is.Not.EqualTo(a));
            var key = Written(await w.Key());
            var tokens = Written(await w.Tokens());
            Assert.That((await w.Key())?.Subject, Is.EqualTo(b.Subject));

            var heard = World.Hear(first);
            var taken = await first.SignInAsGuestAsync(null, null, false);
            Assert.That(taken.Subject, Is.EqualTo(b.Subject), "the first client takes up the newer guest");
            Assert.That(Written(await w.Key()), Is.EqualTo(key), "the newer guest's key stands");
            Assert.That(Written(await w.Tokens()), Is.EqualTo(tokens), "the newer guest's tokens stand");
            Assert.That(heard.Count(c => c.Type == "signed_out"), Is.EqualTo(0));
        }

        [Test]
        public async Task TheOwedCleanupOfADeletedGuestLeavesTheAgeAnswersANewerGuestIsWaitingWith_ControlTheDeletedKeyItselfGoes()
        {
            var (w, first, a) = await DeletedGuest((op, key) => op == "delete" && key == KeyName);
            w.Store.Refuses = (_, _) => false;
            var meta = await Json.Get<IdentityMeta>(w.Store, MetaName) ?? new IdentityMeta();
            meta.GuestRequest = new GuestRequest { BirthDate = "1999-05-05", AcceptedTerms = Terms };
            await Json.Put(w.Store, MetaName, meta);

            var player = await first.SignInAsGuestAsync(null, null, false);
            Assert.That(player.Subject, Is.Not.EqualTo(a), "the waiting answers made the new guest");
            Assert.That((await w.Key())?.Subject, Is.EqualTo(player.Subject));
            Assert.That(w.Guests.Count, Is.EqualTo(2));
        }

        [Test]
        public async Task AProcessRestartBetweenTheTwoStepsLeavesTheNewerGuestAlone_ControlTheDeletedGuestsIdentityIsErased()
        {
            var (w, _, a) = await DeletedGuest((op, key) => op == "delete" && key == KeyName);
            w.Store.Refuses = (_, _) => false;
            var second = w.Start();
            var b = await second.SignInAsGuestAsync("2000-01-01", Terms, false);
            var key = Written(await w.Key());
            var tokens = Written(await w.Tokens());

            var restarted = w.Start();
            Assert.That((await restarted.LoadAsync())?.Subject, Is.EqualTo(b.Subject));
            Assert.That(await restarted.ReleaseAsync(a), Is.True);
            Assert.That(Written(await w.Key()), Is.EqualTo(key));
            Assert.That(Written(await w.Tokens()), Is.EqualTo(tokens));

            var (w2, _, _) = await DeletedGuest((op, k) => op == "delete" && k == KeyName);
            w2.Store.Refuses = (_, _) => false;
            var again = w2.Start();
            await again.LoadAsync();
            Assert.That(await again.ReleaseAsync((await w2.Key())!.Subject!), Is.True);
            Assert.That(await w2.Key(), Is.Null, "with nobody else in between the restart erases the deleted guest's key");
        }

        /// <summary>A guest A whose token delete the store keeps refusing once A is deleted: the sign-out is held to be written again.</summary>
        static Task<(World world, Identity first, string a)> PendingDelete() => DeletedGuest((op, key) => op == "delete" && key == TokensName);

        [Test]
        public async Task ATokenDeleteThatFailedIsNotReplayedOverTheGuestAnotherClientSignedInMeanwhile()
        {
            var (w, first, a) = await PendingDelete();
            var second = w.Start();
            await second.LoadAsync();
            var b = await second.SignInAsGuestAsync("2000-01-01", Terms, false);
            Assert.That(b.Subject, Is.Not.EqualTo(a));
            var tokens = Written(await w.Tokens());
            w.Store.Refuses = (_, _) => false;
            var grants = w.Grants;

            var taken = await first.SignInAsGuestAsync(null, null, false);
            Assert.That(taken.Subject, Is.EqualTo(b.Subject));
            Assert.That(Written(await w.Tokens()), Is.EqualTo(tokens), "the newer guest's tokens stand");
            Assert.That(w.Grants, Is.EqualTo(grants), "no sign-in was needed");
        }

        [Test]
        public async Task TheNewerGuestStaysWhileTheServerCannotBeReached_ControlADeleteThatFailedOnAnUnchangedStoreIsWritten()
        {
            var (w, first, _) = await PendingDelete();
            var second = w.Start();
            await second.LoadAsync();
            var b = await second.SignInAsGuestAsync("2000-01-01", Terms, false);
            var tokens = Written(await w.Tokens());
            w.Store.Refuses = (_, _) => false;
            w.Server.Offline.Add("/oidc/token");
            w.Server.Offline.Add("/oidc/device-key/challenge");
            var taken = await first.SignInAsGuestAsync(null, null, false);
            Assert.That(taken.Subject, Is.EqualTo(b.Subject));
            Assert.That(Written(await w.Tokens()), Is.EqualTo(tokens));

            var (w2, first2, a2) = await PendingDelete();
            Assert.That((await w2.Tokens())?.Subject, Is.EqualTo(a2), "the refused delete left the deleted guest's tokens");
            w2.Store.Refuses = (_, _) => false;
            await first2.SignOutAsync();
            Assert.That(await w2.Tokens(), Is.Null);
        }

        [Test]
        public async Task ASignOutWhoseDeleteFailedIsNotReplayedOverANewerTokenGenerationOfTheSamePlayer()
        {
            var w = new World();
            var first = w.Start();
            await first.SignInAsGuestAsync("2000-01-01", Terms, false);
            var player = first.Player!;
            w.Store.Refuses = (op, key) => op == "delete" && key == TokensName;
            await first.SignOutAsync();
            w.Store.Refuses = (_, _) => false;
            var stored = (await w.Tokens())!;
            stored.AccessToken += ".newer";
            stored.RefreshToken = "rt-newer";
            stored.SignIn = "another-sign-in";
            await Json.Put(w.Store, TokensName, stored);

            var taken = await first.SignInAsGuestAsync(null, null, false);
            Assert.That(taken.Subject, Is.EqualTo(player.Subject));
            Assert.That(Written(await w.Tokens()), Is.EqualTo(Written(stored)), "the newer generation stands");
        }

        [Test]
        public async Task ATokenWriteThatFailedIsNotReplayedOverTheGuestAnotherClientSignedInMeanwhile()
        {
            var w = new World();
            var first = w.Start();
            await first.SignInAsGuestAsync("2000-01-01", Terms, false);
            w.Store.Refuses = (op, key) => op == "set" && key == TokensName;
            await first.AccessTokenAsync(true);
            w.Store.Refuses = (_, _) => false;
            var held = (await w.Tokens())!;
            var other = new StoredTokens { Kind = "guest", Subject = "pw_guest_bbbbbbbbbbbb", AccessToken = "b.access", AccessExpiresAt = held.AccessExpiresAt, RefreshToken = "rt-b", SignIn = "b-sign-in" };
            await Json.Put(w.Store, TokensName, other);

            await first.BeginSignOutAsync();
            Assert.That(Written(await w.Tokens()), Is.EqualTo(Written(other)), "the refresh answer of the earlier player did not overwrite the stored guest");
        }

        [Test]
        public async Task AnEraseIntentWriteThatKeepsFailingTellsOfOneLostSessionOnce_TheCleanupIsDoneWhenTheStoreRecovers_ALaterGuestIsToldOnItsOwn()
        {
            var w = new World();
            var first = w.Start();
            await first.SignInAsGuestAsync("2000-01-01", Terms, false);
            var a = first.Player!.Subject;
            var aKey = (await w.Key())!;
            var heard = World.Hear(first);
            w.Deleted.Add(a);
            w.Store.Refuses = (op, key) => op == "set" && key == NoteName;
            await AsyncAssert.ThrowsAsync<KrtuworksException>(() => first.AccessTokenAsync(true));
            var refused1 = await AsyncAssert.ThrowsAsync<KrtuworksException>(() => first.SignInAsGuestAsync(null, null, false));
            var refused2 = await AsyncAssert.ThrowsAsync<KrtuworksException>(() => first.SignInAsGuestAsync(null, null, false));
            Assert.That(refused1.Code, Is.EqualTo("device_key_refused"));
            Assert.That(refused2.Code, Is.EqualTo("device_key_refused"));
            Assert.That(heard.Where(c => c.Type == "signed_out").Select(c => (c.Reason, c.PreviousSubject)), Is.EqualTo(new[] { ((string?)"account_deleted", (string?)a) }), "one event for the one lost session");

            w.Store.Refuses = (_, _) => false;
            var again = await AsyncAssert.ThrowsAsync<KrtuworksException>(() => first.SignInAsGuestAsync(null, null, false));
            Assert.That(again.Code, Is.EqualTo("birth_date_required"));
            Assert.That(await w.Tokens(), Is.Null, "the stored identity of the deleted guest is gone");
            var key = await w.Key();
            Assert.That(key?.Thumbprint, Is.Not.EqualTo(aKey.Thumbprint), "and so is its key");
            Assert.That(key?.Known, Is.False, "only a new unknown key stands");
            Assert.That(heard.Count(c => c.Type == "signed_out"), Is.EqualTo(1), "the recovery tells nothing again");

            var b = await first.SignInAsGuestAsync("2000-01-01", Terms, false);
            w.Deleted.Add(b.Subject);
            await AsyncAssert.ThrowsAsync<KrtuworksException>(() => first.AccessTokenAsync(true));
            Assert.That(heard.Where(c => c.Type == "signed_out").Select(c => c.PreviousSubject), Is.EqualTo(new[] { a, b.Subject }));
        }

        [Test]
        public async Task AnOpeningThatHasReadTheErasureNoteDoesNotDeleteTheGuestAnotherClientSignsInBeforeItRemovesTheRecord()
        {
            var (w, first, a) = await PendingDelete();
            w.Store.Refuses = (_, _) => false;
            var gate = new TaskCompletionSource<bool>();
            var reached = new TaskCompletionSource<bool>();
            var held = false;
            w.Store.Hold = key =>
            {
                if (key != NoteName || held) return null;
                held = true;
                reached.SetResult(true);
                return gate.Task;
            };
            var second = w.Start();
            var opening = second.LoadAsync();
            await reached.Task;
            var signing = first.SignInAsGuestAsync("2000-01-01", Terms, false);
            await Task.Delay(50);
            gate.SetResult(true);
            var opened = await opening;
            var b = await signing;
            w.Store.Hold = _ => null;

            Assert.That(b.Subject, Is.Not.EqualTo(a));
            Assert.That((await w.Key())?.Subject, Is.EqualTo(b.Subject), "the key pair of the new guest stands");
            Assert.That((await w.Tokens())?.Subject, Is.EqualTo(b.Subject), "the tokens of the new guest stand");
            Assert.That(opened, Is.Null, "the opening judged the deleted guest it read");
        }

        [Test]
        public async Task AnOpeningRemovesTheStoredIdentityOfADeletedGuest_ControlAnotherAccountsRecordStays()
        {
            var (w, _, _) = await PendingDelete();
            w.Store.Refuses = (_, _) => false;
            Assert.That(await w.Start().LoadAsync(), Is.Null);
            Assert.That(await w.Tokens(), Is.Null, "the deleted guest's record is removed");

            var (w2, _, _) = await PendingDelete();
            w2.Store.Refuses = (_, _) => false;
            var stored = (await w2.Tokens())!;
            stored.Subject = "pw_guest_zzzzzzzzzzzz";
            await Json.Put(w2.Store, TokensName, stored);
            Assert.That((await w2.Start().LoadAsync())?.Subject, Is.EqualTo("pw_guest_zzzzzzzzzzzz"));
            Assert.That((await w2.Tokens())?.Subject, Is.EqualTo("pw_guest_zzzzzzzzzzzz"));
        }

        /// <summary>The guest A of this device is deleted on the server and its client signed out; the key stays on the device.</summary>
        static async Task<(World world, Identity first, string a)> DeletedKeyOnDevice()
        {
            var w = new World();
            var first = w.Start();
            await first.SignInAsGuestAsync("2000-01-01", Terms, false);
            var a = first.Player!.Subject;
            await first.SignOutAsync();
            Assert.That((await w.Key())?.Subject, Is.EqualTo(a));
            w.Deleted.Add(a);
            return (w, first, a);
        }

        static async Task<GuestRequest?> KeptRequest(World w) => (await Json.Get<IdentityMeta>(w.Store, MetaName))?.GuestRequest;

        [Test]
        public async Task TheAnswersGivenWithACallThatFindsTheKeyDeletedSurviveAFailedSecondStepAndTheRetryNeedsNone()
        {
            var (w, first, a) = await DeletedKeyOnDevice();
            w.Unavailable = true;
            var failed = await AsyncAssert.ThrowsAsync<KrtuworksException>(() => first.SignInAsGuestAsync("2001-02-03", Terms, false));
            Assert.That(failed.Code, Is.Not.EqualTo("birth_date_required"));
            var kept = await KeptRequest(w);
            Assert.That(kept?.BirthDate, Is.EqualTo("2001-02-03"));
            Assert.That(kept?.AcceptedTerms, Is.EqualTo(Terms));

            w.Unavailable = false;
            var b = await first.SignInAsGuestAsync(null, null, false);
            Assert.That(b.Subject, Is.Not.EqualTo(a));
            Assert.That((await w.Key())?.Subject, Is.EqualTo(b.Subject));
            Assert.That(await KeptRequest(w), Is.Null, "the answers are spent once the guest is made");
        }

        [Test]
        public async Task TheAgeAnswersOfThePreviousGuestAreNotCarried_ARefusalForGoodAndTheOwnRestartStillClearTheKeptAnswers()
        {
            var (none, noneFirst, _) = await DeletedKeyOnDevice();
            var needed = await AsyncAssert.ThrowsAsync<KrtuworksException>(() => noneFirst.SignInAsGuestAsync(null, null, false));
            Assert.That(needed.Code, Is.EqualTo("birth_date_required"));
            Assert.That(await KeptRequest(none), Is.Null);

            var (refused, refusedFirst, _) = await DeletedKeyOnDevice();
            refused.TooYoung = true;
            await AsyncAssert.ThrowsAsync<KrtuworksException>(() => refusedFirst.SignInAsGuestAsync("2020-01-01", Terms, false));
            Assert.That(await KeptRequest(refused), Is.Null, "a refusal no retry changes ends the request");

            var (reset, resetFirst, _) = await DeletedKeyOnDevice();
            reset.Unavailable = true;
            await AsyncAssert.ThrowsAsync<KrtuworksException>(() => resetFirst.SignInAsGuestAsync("2001-02-03", Terms, false));
            await resetFirst.StartNewGuestAsync();
            Assert.That(await KeptRequest(reset), Is.Null);
            reset.Unavailable = false;
            var again = await AsyncAssert.ThrowsAsync<KrtuworksException>(() => resetFirst.SignInAsGuestAsync(null, null, false));
            Assert.That(again.Code, Is.EqualTo("birth_date_required"));
        }

        [Test]
        public async Task TakingUpAGuestAnotherClientMadeIsAFullIdentityChange_ANewClientAlreadyRunningAsItSaysNothing()
        {
            var w = new World();
            var first = w.Start();
            await first.SignInAsGuestAsync("2000-01-01", Terms, false);
            var a = first.Player!.Subject;
            var second = w.Start();
            await second.LoadAsync();
            w.Deleted.Add(a);
            await AsyncAssert.ThrowsAsync<KrtuworksException>(() => second.AccessTokenAsync(true));
            var b = await second.SignInAsGuestAsync("2000-01-01", Terms, false);
            Assert.That(b.Subject, Is.Not.EqualTo(a));

            // From another player: the first client still holds A in memory.
            var heard = World.Hear(first);
            var generation = first.Generation;
            var taken = await first.SignInAsGuestAsync(null, null, false);
            Assert.That(taken.Subject, Is.EqualTo(b.Subject));
            Assert.That(heard.Select(c => (c.Type, c.Player?.Subject)), Is.EqualTo(new[] { ("guest", (string?)b.Subject) }));
            Assert.That(first.Generation, Is.GreaterThan(generation));

            // Already running as B: nothing more is said.
            await first.SignInAsGuestAsync(null, null, false);
            Assert.That(heard.Count, Is.EqualTo(1));
        }

        /// <summary>The guest A of this device has its key refused (not deleted) and two clients of the same store both hold the refusal for it.</summary>
        static async Task<(World world, Identity one, Identity two, string[] shown, string a, DeviceKey aKey)> TwoClientsOnRefusedKey()
        {
            var w = new World();
            var first = w.Start();
            await first.SignInAsGuestAsync("2000-01-01", Terms, false);
            var a = first.Player!.Subject;
            await first.SignOutAsync();
            w.Revoked.Add(a);
            var one = w.Start();
            var two = w.Start();
            var shown = new List<string>();
            foreach (var client in new[] { one, two })
            {
                var e = await AsyncAssert.ThrowsAsync<KrtuworksException>(() => client.SignInAsGuestAsync(null, null, false));
                Assert.That(e.Code, Is.EqualTo("device_key_refused"));
                shown.Add((string)e.Details["keyThumbprint"]!);
            }
            var aKey = (await w.Key())!;
            Assert.That(shown[0], Is.EqualTo(aKey.Thumbprint), "the refusal names the key it is about");
            return (w, one, two, shown.ToArray(), a, aKey);
        }

        [Test]
        public async Task ANewGuestChoiceMadeOnAScreenThatStoodOpenWhileAnotherClientMovedOnChangesNeitherTheKeyNorTheSessionOfTheNewerGuest()
        {
            var (w, one, two, shown, a, aKey) = await TwoClientsOnRefusedKey();
            await two.StartNewGuestAsync(shown[1]);
            Assert.That(await w.Key(), Is.Null, "the real reset drops the refused key");
            var b = await two.SignInAsGuestAsync("2000-01-01", Terms, false);
            Assert.That(b.Subject, Is.Not.EqualTo(a));
            var bKey = (await w.Key())!;
            var bTokens = Written(await w.Tokens());
            Assert.That(bKey.Thumbprint, Is.Not.EqualTo(aKey.Thumbprint));
            Assert.That(bKey.Subject, Is.EqualTo(b.Subject));

            await one.StartNewGuestAsync(shown[0]);
            Assert.That(Written(await w.Key()), Is.EqualTo(Written(bKey)), "the stale choice leaves the newer key");
            Assert.That(Written(await w.Tokens()), Is.EqualTo(bTokens), "and its tokens");
            Assert.That((await one.SignInAsGuestAsync(null, null, false)).Subject, Is.EqualTo(b.Subject), "the client with the stale screen takes up the newer guest");

            await w.Store.DeleteAsync(TokensName);
            var restarted = w.Start();
            Assert.That((await restarted.SignInAsGuestAsync(null, null, false)).Subject, Is.EqualTo(b.Subject), "after a restart the newer guest opens with its key");
        }

        [Test]
        public async Task AStaleNewGuestChoiceDoesNotDropTheAgeAnswersAnotherClientWaitsWith_ControlAChoiceForTheKeyTheDeviceHoldsDropsThem()
        {
            var (w, one, two, shown, _, _) = await TwoClientsOnRefusedKey();
            await two.StartNewGuestAsync(shown[1]);
            w.Unavailable = true;
            await AsyncAssert.ThrowsAsync<KrtuworksException>(() => two.SignInAsGuestAsync("2000-01-01", Terms, false));
            var waiting = await KeptRequest(w);
            Assert.That(waiting, Is.Not.Null, "the answers wait for the retry");
            await one.StartNewGuestAsync(shown[0]);
            Assert.That((await KeptRequest(w))?.BirthDate, Is.EqualTo(waiting!.BirthDate));

            var current = (await w.Key())!;
            await one.StartNewGuestAsync(current.Thumbprint, current.Attempts);
            Assert.That(await w.Key(), Is.Null);
            Assert.That(await KeptRequest(w), Is.Null);
        }

        static IEnumerable<TestCaseData> AnswersCases()
        {
            yield return new TestCaseData(new Func<string, string, bool>((_, _) => false)).SetName("NoExtraFailure");
            yield return new TestCaseData(new Func<string, string, bool>((op, key) => op == "delete" && key == KeyName)).SetName("TheKeyDeleteFails");
            yield return new TestCaseData(new Func<string, string, bool>((op, key) => op == "set" && key == NoteName)).SetName("TheDeletionMarkerCannotBeSavedAndTheOldAccountAnswersDeletedAgain");
        }

        [TestCaseSource(nameof(AnswersCases))]
        public async Task TheAnswersOfANewGuestSurviveAFailedCallAndTheRetryWithoutAnswersMakesTheGuest(Func<string, string, bool> refuses)
        {
            var (w, first, a) = await DeletedKeyOnDevice();
            w.Unavailable = true;
            w.Store.Refuses = refuses;
            await AsyncAssert.ThrowsAsync<KrtuworksException>(() => first.SignInAsGuestAsync("2001-02-03", Terms, false));
            var kept = await KeptRequest(w);
            Assert.That(kept?.BirthDate, Is.EqualTo("2001-02-03"), "the answers are kept");
            Assert.That(kept?.AcceptedTerms, Is.EqualTo(Terms));

            w.Unavailable = false;
            w.Store.Refuses = (_, _) => false;
            var b = await first.SignInAsGuestAsync(null, null, false);
            Assert.That(b.Subject, Is.Not.EqualTo(a));
            Assert.That((await w.Key())?.Subject, Is.EqualTo(b.Subject));
            Assert.That(w.Guests.Count, Is.EqualTo(2));
            Assert.That(await KeptRequest(w), Is.Null, "the answers are spent once the guest is made");

            // Control: with no answers kept and none given, the age screen is asked for.
            var (none, noneFirst, _) = await DeletedKeyOnDevice();
            none.Store.Refuses = refuses;
            var failed = await AsyncAssert.ThrowsAsync<KrtuworksException>(() => noneFirst.SignInAsGuestAsync(null, null, false));
            Assert.That(failed.Code, Is.EqualTo("birth_date_required").Or.EqualTo("device_key_refused"));
            none.Store.Refuses = (_, _) => false;
            var needed = await AsyncAssert.ThrowsAsync<KrtuworksException>(() => noneFirst.SignInAsGuestAsync(null, null, false));
            Assert.That(needed.Code, Is.EqualTo("birth_date_required"));
        }

        sealed class MovingOnHost : IUiHost
        {
            readonly Func<Task> moveOn;
            internal readonly List<UiScreenKind> Shown = new List<UiScreenKind>();

            internal MovingOnHost(Func<Task> moveOn) => this.moveOn = moveOn;

            sealed class Dialog : IUiDialog
            {
                readonly UiAnswerQueue answers = new UiAnswerQueue();
                public Task<UiAnswer> NextAnswerAsync() => answers.NextAsync();
                public void Update(UiScreen screen) { }
                public void Close() => answers.Close();
                internal void Post(UiAnswer answer) => answers.Post(answer);
            }

            sealed class Reminder : IUiReminder
            {
                public Task<UiReminderAnswer> Answer => new TaskCompletionSource<UiReminderAnswer>().Task;
                public void Close() { }
            }

            public IUiDialog Show(UiScreen screen)
            {
                Shown.Add(screen.Kind);
                var dialog = new Dialog();
                if (!(screen is ErrorScreen)) throw new InvalidOperationException($"unexpected {screen.Kind} screen");
                // The screen stood open while another client started a new guest; the player then chooses to start again.
                moveOn().ContinueWith(_ => dialog.Post(UiAnswer.StartOver));
                return dialog;
            }

            public IUiReminder Remind() => new Reminder();
        }

        [Test]
        public async Task TheReadyMadeScreenOfARefusedKeyAnsweredAfterAnotherClientStartedANewGuestTakesUpThatGuestAndLeavesItsKey()
        {
            var w = new World();
            w.Server.ConfigRoute(new JObject());
            Task<KrtuworksClient> Client() => KrtuworksClient.InitializeAsync(w.Server.Options(new MemoryStore(), extra: o => o.Secrets = w.Store));
            var first = await Client();
            await first.SignInAsGuestAsync("2000-01-01", Terms);
            var a = first.Player!.Subject;
            await first.SignOutAsync();
            w.Revoked.Add(a);
            var other = await Client();
            var host = new MovingOnHost(async () =>
            {
                await other.StartNewGuestAsync();
                await other.SignInAsGuestAsync("2000-01-01", Terms);
            });
            var ui = new KrtuworksUi(await Client(), host, new KrtuworksUiOptions { Locale = "en", OpenUrl = _ => { }, Now = () => new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero), PlatformSaveConflicts = false });
            var result = await ui.EnsurePlayerAsync();
            var bKey = (await w.Key())!;
            Assert.That(host.Shown, Is.EqualTo(new[] { UiScreenKind.Error }));
            Assert.That(result.Outcome, Is.EqualTo(UiOutcome.SignedIn));
            Assert.That(result.Player!.Subject, Is.EqualTo(bKey.Subject));
            Assert.That(bKey.Subject, Is.Not.EqualTo(a));
            Assert.That((await w.Tokens())!.Subject, Is.EqualTo(bKey.Subject));
        }

        [Test]
        public async Task ANewGuestChoiceWithoutAKeyIsAboutTheKeyThisClientWasRefusedFor_StaleAfterAnotherClientMovedOnItChangesNothing()
        {
            var (w, one, two, _, a, _) = await TwoClientsOnRefusedKey();
            await two.StartNewGuestAsync();
            Assert.That(await w.Key(), Is.Null, "a single client's reset drops the refused key");
            var b = await two.SignInAsGuestAsync("2000-01-01", Terms, false);
            var bKey = Written(await w.Key());
            var bTokens = Written(await w.Tokens());

            await one.StartNewGuestAsync();
            Assert.That(Written(await w.Key()), Is.EqualTo(bKey));
            Assert.That(Written(await w.Tokens()), Is.EqualTo(bTokens));
            Assert.That((await one.SignInAsGuestAsync(null, null, false)).Subject, Is.EqualTo(b.Subject));
            Assert.That(b.Subject, Is.Not.EqualTo(a));
        }
    }
}
