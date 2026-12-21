#nullable enable
using System.Collections.Generic;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Krtuworks
{
    public enum PlayerKind { Guest, Account }

    public sealed class Player
    {
        public PlayerKind Kind;
        /// <summary>The id this app knows the player by: the same on every device, never the Krtuworks ID itself.</summary>
        public string Subject = "";
        public string? Username;
        public string? Picture;
    }

    /// <summary>
    /// signed_in · guest · signed_out (`Reason` `account_deleted` when the server said the account is gone) · merged · deletion_pending · sanctioned ·
    /// merging (the server answered 409 `account_merging` to this player's call: told once per episode) · merging_ended (the first call answered after it)
    /// </summary>
    public sealed class IdentityChange
    {
        public string Type = "";
        public Player? Player;
        public bool Promoted;
        public bool Created;
        public string? Reason;
        public string? PreviousSubject;
        public string? MergedInto;
    }

    /// <summary>A console's sign-in: show <see cref="UserCode"/> and <see cref="VerificationUri"/> (or a QR of the complete one).</summary>
    public sealed class DeviceLink
    {
        public string UserCode = "";
        public string VerificationUri = "";
        public string VerificationUriComplete = "";
        public int ExpiresIn;
        public int Interval = 5;
        internal string DeviceCode = "";
        /// <summary>The epoch this sign-in started from: a sign-out or another sign-in after it ends this one with `context_changed`.</summary>
        internal long Epoch;
    }
}

namespace Krtuworks.Internal
{
    /// <summary>Whom a sign-out is for, taken when it starts: the player then, and that player's refresh token.</summary>
    internal sealed class SignOutTicket
    {
        internal string? Subject;
        internal string? SignIn;
        internal string? RefreshToken;
        internal string? Via;
    }

    internal sealed class StoredTokens
    {
        [JsonProperty("kind")] public string Kind = "guest";
        [JsonProperty("subject")] public string Subject = "";
        [JsonProperty("username")] public string? Username;
        [JsonProperty("picture")] public string? Picture;
        [JsonProperty("accessToken")] public string AccessToken = "";
        /// <summary>Milliseconds on the server's clock.</summary>
        [JsonProperty("accessExpiresAt")] public long AccessExpiresAt;
        [JsonProperty("refreshToken")] public string? RefreshToken;
        /// <summary>`oidc` (the token endpoint) or `device` (a console: refreshed through the device broker).</summary>
        [JsonProperty("via")] public string Via = "oidc";
        /// <summary>Marks one sign-in: a refresh keeps it, a new sign-in (also of the same player) gets a new one. Absent in tokens stored before it existed.</summary>
        [JsonProperty("signIn")] public string? SignIn;
    }

    /// <summary>The session a sign-out or a deletion is for: only a stored record of it goes (a record of this subject, and of this sign-in when it is named).</summary>
    internal sealed class EndedSession
    {
        internal readonly string? Subject;
        internal readonly string? SignIn;

        internal EndedSession(string? subject, string? signIn)
        {
            Subject = subject;
            SignIn = signIn;
        }
    }

    internal sealed class GuestRequest
    {
        [JsonProperty("birthDate")] public string BirthDate = "";
        [JsonProperty("acceptedTerms")] public string AcceptedTerms = "";
    }

    internal sealed class IdentityMeta
    {
        [JsonProperty("epoch")] public long Epoch;
        [JsonProperty("waitingOwners")] public List<string> WaitingOwners = new List<string>();
        [JsonProperty("guestRequest")] public GuestRequest? GuestRequest;
        /// <summary>
        /// The player signed out on purpose: the launch does not sign them back in on its own (the phone game identity). Set only by the
        /// explicit sign-out (never by an expired or revoked sign-in, a deleted or merged account); cleared by any successful interactive sign-in.
        /// </summary>
        [JsonProperty("signedOutByPlayer")] public bool SignedOutByPlayer;
    }

    internal sealed class PendingSignIn
    {
        [JsonProperty("verifier")] public string Verifier = "";
        [JsonProperty("nonce")] public string Nonce = "";
        [JsonProperty("redirectUri")] public string RedirectUri = "";
        [JsonProperty("epoch")] public long Epoch;
        [JsonProperty("startedAt")] public long StartedAt;
        /// <summary>The subject of the guest whose proof this sign-in carried (`krtu_guest`); null when no guest was carried.</summary>
        [JsonProperty("carried")] public string? Carried;
    }
}
