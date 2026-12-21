#nullable enable
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Krtuworks.Internal;
using Newtonsoft.Json.Linq;

namespace Krtuworks
{
    /// <summary>The server's token endpoint: a form sent to it, and the stored tokens made of its answer.</summary>
    internal sealed class TokenEndpoint
    {
        readonly Resolved opts;
        readonly IHttpTransport http;
        readonly Clock clock;

        internal TokenEndpoint(Resolved opts, IHttpTransport http, Clock clock)
        {
            this.opts = opts;
            this.http = http;
            this.clock = clock;
        }

        internal Task<Answer> Token(Dictionary<string, string?> fields, string? path = null, string? clientId = null)
        {
            fields["client_id"] = clientId ?? opts.ClientId;
            return Wire.Send(http, clock, Wire.Form($"{opts.IdOrigin}{path ?? "/oidc/token"}", fields));
        }

        /// <summary><paramref name="renewal"/>: the same sign-in going on (a refresh), which keeps its marker; anything else is a new sign-in.</summary>
        internal StoredTokens TokensFrom(JObject? json, string kind, StoredTokens? previous, string via = "oidc", bool renewal = false)
        {
            var access = json?["access_token"]?.Type == JTokenType.String ? (string?)json["access_token"] : null;
            if (string.IsNullOrEmpty(access)) throw new KrtuworksException("invalid_response", "The token answer carries no access token.");
            var claims = Jwt.Claims(access!);
            var id = json?["id_token"]?.Type == JTokenType.String ? Jwt.Claims((string)json["id_token"]!) : null;
            var subject = (string?)claims["sub"] ?? (string?)id?["sub"] ?? "";
            if (subject == "") throw new KrtuworksException("invalid_response", "The access token names no player.");
            var same = previous?.Subject == subject;
            var exp = claims["exp"]?.Type == JTokenType.Integer ? (long)claims["exp"]! * 1000 : clock.ServerNowMs + 600_000;
            return new StoredTokens
            {
                Kind = kind,
                Subject = subject,
                Username = (string?)id?["preferred_username"] ?? (same ? previous!.Username : null),
                Picture = (string?)id?["picture"] ?? (same ? previous!.Picture : null),
                AccessToken = access!,
                AccessExpiresAt = exp,
                RefreshToken = json?["refresh_token"]?.Type == JTokenType.String ? (string)json["refresh_token"]! : same ? previous!.RefreshToken : null,
                Via = via,
                // A refresh keeps the sign-in as it is, also one stored before sign-ins were marked (none).
                SignIn = renewal && same ? previous!.SignIn : Guid.NewGuid().ToString(),
            };
        }
    }
}
