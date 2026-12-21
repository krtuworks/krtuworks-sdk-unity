#nullable enable
using Krtuworks.Internal;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace Krtuworks
{
    /// <summary>The player's card in this app: named fields the app keeps for them on the server.</summary>
    internal sealed class ProfileApi
    {
        readonly Resolved options;
        readonly Api api;

        internal ProfileApi(Resolved options, Api api)
        {
            this.options = options;
            this.api = api;
        }

        static PlayerProfile ProfileOf(JObject? json) => new PlayerProfile
        {
            Fields = (json?["fields"] as JObject)?.Properties().ToDictionary(p => p.Name, p => p.Value) ?? new Dictionary<string, JToken>(),
            UpdatedAt = json?["updatedAt"]?.Type == JTokenType.String ? (string?)json["updatedAt"] : null,
        };

        internal async Task<PlayerProfile> GetAsync() => ProfileOf((await api.PlayerAsync("/v1/me/profile", new PlayerCall())).Json);

        /// <summary>
        /// Reports another player's profile picture: <paramref name="subject"/> is the id your app knows them
        /// by, the reason one of <see cref="AvatarReportReasons"/>, an optional note of at most 300 characters. Once per player
        /// and picture (again answers true: already reported), at most 10 a day. Needs a connection.
        /// </summary>
        internal async Task<bool> ReportAvatarAsync(string subject, string reason, string? note)
        {
            var (path, json) = AvatarReportReasons.Body(subject, reason, note);
            var answer = await api.PlayerAsync(path, new PlayerCall { Method = "POST", Json = json });
            return answer.Json?["already"]?.Type == JTokenType.Boolean && (bool)answer.Json["already"]!;
        }

        internal async Task<PlayerProfile> UpdateAsync(IDictionary<string, object?> fields)
        {
            var body = new JObject { ["fields"] = JObject.FromObject(fields), ["platform"] = options.Platform, ["build"] = options.Build };
            return ProfileOf((await api.PlayerAsync("/v1/me/profile", new PlayerCall { Method = "PUT", Json = body })).Json);
        }
    }
}
