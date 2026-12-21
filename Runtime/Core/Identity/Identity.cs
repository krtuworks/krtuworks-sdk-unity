#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Krtuworks.Internal;
using Newtonsoft.Json.Linq;

namespace Krtuworks
{
    /// <summary>Who plays on this device: the sign-ins, the tokens and what ends a sign-in. Each subject has its own class; this one wires them.</summary>
    internal sealed class Identity
    {
        internal const string DeviceKeyGrant = GuestSignIn.DeviceKeyGrant;
        internal const string PlatformIdentityGrant = PlatformIdentitySignIn.PlatformIdentityGrant;
        internal const string DeviceCodeGrant = DeviceLinkSignIn.DeviceCodeGrant;
        internal const string CurrentTerms = ContractData.Terms;

        readonly IdentityState state;
        readonly TokenRefresh tokens;
        readonly SessionEnds ends;
        readonly GuestSignIn guests;
        readonly BrowserSignIn browser;
        readonly PlatformIdentitySignIn platformSignIn;
        readonly DeviceLinkSignIn deviceLink;
        readonly SignOutFlow signOut;

        internal Identity(Resolved opts, IKrtuStore store, ISecretStore secrets, IHttpTransport http, Clock clock, IPlatformServices? platform)
        {
            state = new IdentityState(opts, store, secrets);
            var endpoint = new TokenEndpoint(opts, http, clock);
            ends = new SessionEnds(state, secrets);
            guests = new GuestSignIn(opts, secrets, http, clock, platform, state, endpoint, ends);
            tokens = new TokenRefresh(opts, secrets, clock, state, endpoint, ends, guests.AgainAsync);
            browser = new BrowserSignIn(opts, secrets, clock, state, endpoint, guests);
            platformSignIn = new PlatformIdentitySignIn(state, endpoint);
            deviceLink = new DeviceLinkSignIn(opts, state, endpoint);
            signOut = new SignOutFlow(state, endpoint);
        }

        /// <summary>The sign-in the player plays in now; bumped whenever the signed-in player changes, so an answer made for another one is dropped.</summary>
        internal int Generation => Volatile.Read(ref state.Generation);

        internal event Action<IdentityChange>? Changed
        {
            add => state.Changed += value;
            remove => state.Changed -= value;
        }

        /// <summary>Completes once the listeners heard every change told before the call: a sign-in may return before they did (its notice waits behind an identity section open elsewhere, or behind a handler still running).</summary>
        internal Task HeardAsync() => state.HeardAsync();

        /// <summary>How many changes were told so far: a wait that ends with more told than it began with has more to wait for.</summary>
        internal long ToldSoFar => state.ToldSoFar;

        /// <summary>The server said the account of a player who already left is deleted.</summary>
        internal event Action<string>? LeftDeleted
        {
            add => state.LeftDeleted += value;
            remove => state.LeftDeleted -= value;
        }

        internal Task<Player?> LoadAsync() => state.LoadAsync();

        /// <summary>The identity the device keeps of the deleted account `subject` is gone (or is another player's); false when the store refuses.</summary>
        internal Task<bool> ReleaseAsync(string subject) => state.ReleaseAsync(subject);

        internal Player? Player => state.Player;

        internal Task<IdentityMeta> MetaAsync() => state.MetaAsync();

        internal Task<List<string>> WaitingOwnersAsync() => state.WaitingOwnersAsync();

        /// <summary>The merge of `subject` is settled: it no longer waits, and its guest key (retired by the server) goes.</summary>
        internal Task ForgetWaitingOwnerAsync(string subject, bool retiredKey = false) => state.ForgetWaitingOwnerAsync(subject, retiredKey);

        /// <summary>True while the server answers this player's calls with `account_merging`.</summary>
        internal bool Merging => state.Merging;

        internal void NoteMerging(string owner, bool nowMerging) => state.NoteMerging(owner, nowMerging);

        // ── Tokens ──────────────────────────────────────────────────────────

        internal Task<string> AccessTokenAsync(bool force = false) => tokens.AccessTokenAsync(force);

        internal Task<(string AccessToken, string Subject)> CredentialsAsync(bool force = false) => tokens.CredentialsAsync(force);

        /// <summary>The server said the account of `subject` is gone (401 account_deleted on that player's call).</summary>
        internal Task MarkDeletedAsync(string subject) => ends.MarkDeletedAsync(subject);

        /// <summary>The server said a player's account went into another one (401 account_merged on that player's call).</summary>
        internal Task MarkMergedAsync(string previousSubject, string? mergedInto) => ends.MarkMergedAsync(previousSubject, mergedInto);

        // ── Guests ──────────────────────────────────────────────────────────

        internal Task<string> GuestProofAsync(string purpose) => guests.GuestProofAsync(purpose);

        internal void CancelTicket(string? ticket) => guests.CancelTicket(ticket);

        internal static string? TermsIn(string text) => GuestSignIn.TermsIn(text);

        internal Task<Player> SignInAsGuestAsync(string? birthDate, string? acceptedTerms, bool viaTicket) => guests.SignInAsync(birthDate, acceptedTerms, viaTicket);

        /// <summary>After the server refused this device's guest key: forgets the key so the next guest is a new one (the age screen).</summary>
        internal Task StartNewGuestAsync(string? refusedKey = null, long? refusedAttempt = null) => guests.StartNewGuestAsync(refusedKey, refusedAttempt);

        // ── The other sign-ins ──────────────────────────────────────────────

        internal Task<string> BeginSignInAsync(string redirectUri, bool carryGuest = true) => browser.BeginAsync(redirectUri, carryGuest);

        internal Task<Player> CompleteSignInAsync(string callbackUrl) => browser.CompleteAsync(callbackUrl);

        internal Task<Player> SignInWithBrowserAsync(Action<string> openBrowser, CancellationToken cancel, bool carryGuest = true) => browser.WithBrowserAsync(openBrowser, cancel, carryGuest);

        /// <summary>A phone's return address: the app's own scheme (RFC 8252 §7.1), registered for every app's native client.</summary>
        internal string AppScheme => browser.AppScheme;

        internal Task<Player> SignInWithAppAsync(Func<string, string, CancellationToken, Task<string>> authenticate, CancellationToken cancel, bool carryGuest = true) =>
            browser.WithAppAsync(authenticate, cancel, carryGuest);

        internal Task<Player> SignInWithPlatformAsync(string provider, JObject proof) => platformSignIn.SignInAsync(provider, proof);

        internal Task<DeviceLink> StartDeviceLinkAsync(string? deviceName) => deviceLink.StartAsync(deviceName);

        internal Task<Player> FinishDeviceLinkAsync(DeviceLink link, CancellationToken cancel) => deviceLink.FinishAsync(link, cancel);

        // ── Signing out ─────────────────────────────────────────────────────

        internal Task<bool> SignedOutByPlayerAsync() => signOut.ByPlayerAsync();

        /// <summary>Forgets the player on this device (a guest's key stays: signing in as the guest again reaches it).</summary>
        internal async Task SignOutAsync() => await FinishSignOutAsync(await BeginSignOutAsync());

        /// <summary>The sign-in a sign-out was started for is still the one this instance plays with.</summary>
        internal bool Holds(SignOutTicket ticket) => state.Holds(ticket);

        internal Task<SignOutTicket> BeginSignOutAsync() => signOut.BeginAsync();

        internal Task<bool> FinishSignOutAsync(SignOutTicket ticket) => signOut.FinishAsync(ticket);
    }
}
