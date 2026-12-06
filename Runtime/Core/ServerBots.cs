#nullable enable
#if UNITY_SERVER || UNITY_EDITOR
// The server side of the bot pool. Compiled only for dedicated server builds and the editor: a player build never contains it,
// and it is the one part of the SDK that needs the app's server credential.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Krtuworks.Internal;
using Newtonsoft.Json.Linq;

namespace Krtuworks
{
    /// <summary>The app's server credential: a client id and its secret, from the owner or the partner console.</summary>
    public sealed class ServerCredential
    {
        public string ClientId = "";
        public string ClientSecret = "";
    }

    /// <summary>One bot of the pool.</summary>
    public sealed class PoolBot
    {
        /// <summary>The id your app knows the bot by, the same for every draw.</summary>
        public string Subject = "";
        public string Username = "";
        /// <summary>The bot picture's address, null when it has none.</summary>
        public string? Picture;
        /// <summary>ISO 3166-1 alpha-2.</summary>
        public string Country = "";
        public string JoinedOn = "";
    }

    /// <summary>What to draw. <see cref="DrawId"/> null: a fresh draw; the one a failed call carried: that draw again.</summary>
    public sealed class BotDrawInput
    {
        /// <summary>1 to 100.</summary>
        public int Count;
        /// <summary>Subjects not to draw (at most 500); two draws can return the same bot.</summary>
        public IReadOnlyList<string>? Exclude;
        /// <summary>A UUIDv7 made for this draw.</summary>
        public string? DrawId;
    }

    public sealed class BotDrawResult
    {
        /// <summary>The draw this answer belongs to: send it again to get the same bots.</summary>
        public string DrawId = "";
        /// <summary>Shorter than <see cref="Requested"/>, or empty, when the pool could not give them all.</summary>
        public List<PoolBot> Bots = new List<PoolBot>();
        public int Requested;
        /// <summary>How many bots the pool could give now.</summary>
        public int Available;
    }

    /// <summary>Server side only: draws bots from the pool (`POST /v1/apps/{slug}/bots/draw`).</summary>
    public sealed class KrtuworksServerBots
    {
        static readonly Regex UuidV7 = new Regex("^[0-9a-f]{8}-[0-9a-f]{4}-7[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$", RegexOptions.IgnoreCase);
        static readonly Regex Slug = new Regex("^[a-z0-9][a-z0-9-]{0,62}$");

        readonly string slug;
        readonly ServerCredential credential;
        readonly IHttpTransport http;
        readonly string idOrigin;
        readonly string devOrigin;
        readonly Clock clock = new Clock();
        readonly object gate = new object();
        string? token;
        long tokenUntilMs;

        /// <param name="http">For tests and proxies; the platform's default transport otherwise.</param>
        public KrtuworksServerBots(string slug, ServerCredential credential, IHttpTransport? http = null, string idOrigin = "https://id.krtuworks.com", string devOrigin = "https://dev.krtuworks.com")
        {
            if (!Slug.IsMatch(slug ?? "")) throw new ArgumentException("The app slug is not valid.", nameof(slug));
            if (string.IsNullOrEmpty(credential?.ClientId) || string.IsNullOrEmpty(credential?.ClientSecret)) throw new ArgumentException("No server credential.", nameof(credential));
            this.slug = slug!;
            this.credential = credential!;
            this.http = http ?? new HttpClientTransport();
            this.idOrigin = idOrigin.TrimEnd('/');
            this.devOrigin = devOrigin.TrimEnd('/');
        }

        /// <summary>The draw an error belongs to (set on every error a draw raises): repeat with it after a network error or a 503.</summary>
        public static string? DrawIdOf(KrtuworksException error) => (string?)error.Details["drawId"];

        /// <summary>
        /// Draws bots from the pool. It never repeats a draw by itself: after a network error or a 503 call it again with
        /// <see cref="BotDrawInput.DrawId"/> from <see cref="DrawIdOf"/>. Errors carry the server's code: `bot_pool_not_enabled` (403),
        /// `draw_id_reused` and `draw_id_expired` (409).
        /// </summary>
        public async Task<BotDrawResult> DrawAsync(BotDrawInput input)
        {
            var drawId = input.DrawId ?? Ids.UuidV7();
            if (input.Count < 1 || input.Count > 100) throw new ArgumentException("Count is 1 to 100.", nameof(input));
            if ((input.Exclude?.Count ?? 0) > 500) throw new ArgumentException("At most 500 excluded subjects.", nameof(input));
            if (!UuidV7.IsMatch(drawId)) throw new ArgumentException("DrawId is not a UUIDv7.", nameof(input));
            try
            {
                var body = new JObject { ["drawId"] = drawId, ["count"] = input.Count };
                if (input.Exclude != null && input.Exclude.Count > 0) body["exclude"] = new JArray(input.Exclude);
                var answer = await Post($"/v1/apps/{slug}/bots/draw", body.ToString(Newtonsoft.Json.Formatting.None), false);
                if (answer.Status == 401) answer = await Post($"/v1/apps/{slug}/bots/draw", body.ToString(Newtonsoft.Json.Formatting.None), true);
                if (answer.Status < 200 || answer.Status >= 300) throw Wire.ErrorOf(answer);
                var json = answer.Json ?? new JObject();
                var result = new BotDrawResult { DrawId = drawId, Requested = (int?)json["requested"] ?? input.Count, Available = (int?)json["available"] ?? 0 };
                foreach (var b in (json["bots"] as JArray ?? new JArray()).OfType<JObject>())
                    result.Bots.Add(new PoolBot
                    {
                        Subject = (string?)b["subject"] ?? "", Username = (string?)b["username"] ?? "", Picture = b["picture"]?.Type == JTokenType.String ? (string?)b["picture"] : null,
                        Country = (string?)b["country"] ?? "", JoinedOn = (string?)b["joinedOn"] ?? "",
                    });
                return result;
            }
            catch (KrtuworksException err)
            {
                var details = (JObject)err.Details.DeepClone();
                details["drawId"] = drawId;
                throw new KrtuworksException(err.Code, err.Message, err.Status, err.RetryAfter, details, err);
            }
        }

        async Task<Answer> Post(string path, string body, bool fresh)
        {
            var access = await AccessToken(fresh);
            var call = new HttpCall { Method = "POST", Url = devOrigin + path, Body = Encoding.UTF8.GetBytes(body) };
            call.Headers["authorization"] = $"Bearer {access}";
            call.Headers["content-type"] = "application/json";
            return await Wire.Send(http, clock, call);
        }

        /// <summary>The server token (ten minutes), asked for again a minute before it ends or when the server refused it.</summary>
        async Task<string> AccessToken(bool fresh)
        {
            lock (gate)
            {
                if (!fresh && token != null && tokenUntilMs > DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 60_000) return token;
            }
            var basic = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{Uri.EscapeDataString(credential.ClientId)}:{Uri.EscapeDataString(credential.ClientSecret)}"));
            var form = $"grant_type=client_credentials&resource={Uri.EscapeDataString(devOrigin)}&scope=app%3Aserver";
            var call = new HttpCall { Method = "POST", Url = idOrigin + "/oidc/token", Body = Encoding.UTF8.GetBytes(form) };
            call.Headers["authorization"] = $"Basic {basic}";
            call.Headers["content-type"] = "application/x-www-form-urlencoded";
            var answer = await Wire.Send(http, clock, call);
            var value = answer.Json?["access_token"]?.Type == JTokenType.String ? (string?)answer.Json["access_token"] : null;
            if (answer.Status != 200 || value == null) throw Wire.ErrorOf(answer);
            var seconds = answer.Json?["expires_in"]?.Type == JTokenType.Integer ? (int)answer.Json["expires_in"]! : 600;
            lock (gate)
            {
                token = value;
                tokenUntilMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + seconds * 1000L;
            }
            return value;
        }
    }
}
#endif
