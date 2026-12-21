#nullable enable
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace Krtuworks.Internal
{
    /// <summary>The server's answers about ads read into the SDK's types, and the results every ad call can end in.</summary>
    internal static class AdsWire
    {
        internal static string? TextOrNull(JToken? value) => value != null && value.Type == JTokenType.String ? (string?)value : null;

        internal static bool Yes(JToken? value) => value != null && value.Type == JTokenType.Boolean && (bool)value;

        static long WholeOf(JToken? value) => value != null && value.Type == JTokenType.Integer ? (long)value : 0;

        static IEnumerable<JObject> Objects(JToken? value) => value is JArray array ? array.OfType<JObject>() : Enumerable.Empty<JObject>();

        /// <summary>The server's refusals of a claim that mean "not for this device or not any more": a result, not a failure.</summary>
        internal static bool UnavailableCode(string code) =>
            code == "ads_not_allowed" || code == "ad_already_shown" || code == "ad_taken_elsewhere" || code == "ad_exempt" || code == "ad_not_found" || code == "ticket_not_found" ||
            code == "ticket_already_claimed" || code == "ticket_taken_elsewhere" || code == "ticket_expired" || code == "daily_cap_reached" || code == "ad_overlaps_other";

        internal static AdResult Unavailable(string reason) => new AdResult { Outcome = AdOutcome.Unavailable, Reason = reason };

        /// <summary>A successful answer that still withholds the right to show: a replay of an earlier claim whose session ended or whose reward was settled meanwhile answers 200 with `mayShow` false.</summary>
        internal static AdResult NotShowable(Answer answer) => Unavailable(Yes(answer.Json?["replayed"]) ? "replayed_not_showable" : "no_show");

        internal static AdResult Showed(AdShow shown) =>
            shown.Kind == AdShowKind.Shown ? new AdResult { Outcome = AdOutcome.Shown } : new AdResult { Outcome = AdOutcome.Failed, Reason = shown.Reason };

        /// <summary>The placement a call names as the status read describes it; the answer is also the age rule's.</summary>
        internal static AdPlacementStatus? Find(AdsStatus status, string placement) => status.Placements.FirstOrDefault(p => p.Placement == placement);

        internal static AdReward RewardOf(JToken? raw) => new AdReward { Currency = TextOrNull(raw?["currency"]), Amount = WholeOf(raw?["amount"]), Item = TextOrNull(raw?["item"]), Qty = (int)WholeOf(raw?["qty"]) };

        static AdMode ModeOf(JToken? value)
        {
            switch (TextOrNull(value))
            {
                case "STANDARD": return AdMode.Standard;
                case "NON_PERSONALIZED": return AdMode.NonPersonalized;
                default: return AdMode.Off;
            }
        }

        internal static AdsStatus StatusOf(JObject body) => new AdsStatus
        {
            Enabled = Yes(body["enabled"]),
            PlatformEligible = Yes(body["platformEligible"]),
            Mode = ModeOf(body["adMode"]),
            AdFree = Yes(body["exempt"]?["adFree"]),
            SeasonPass = Yes(body["exempt"]?["seasonPass"]),
            Placements = Objects(body["placements"]).Select(p => new AdPlacementStatus
            {
                Placement = TextOrNull(p["placement"]) ?? "",
                Type = TextOrNull(p["type"]) ?? "",
                Available = Yes(p["available"]),
                RewardKind = TextOrNull(p["rewardKind"]),
                Reward = p["reward"] is JObject reward ? RewardOf(reward) : null,
                RemainingToday = p["remainingToday"]?.Type == JTokenType.Integer ? (int?)(long)p["remainingToday"]! : null,
                Network = TextOrNull(p["network"]) ?? "",
                Unit = TextOrNull(p["unit"]),
                IntervalHours = p["intervalHours"]?.Type == JTokenType.Integer ? (int?)(long)p["intervalHours"]! : null,
                Unsupported = Yes(p["unsupported"]),
            }).ToList(),
            Offers = Objects(body["offers"]).Select(o => new AdOffer
            {
                TicketId = TextOrNull(o["ticketId"]) ?? "",
                Ref = TextOrNull(o["ref"]) ?? "",
                Placement = TextOrNull(o["placement"]) ?? "",
                Kind = TextOrNull(o["kind"]) ?? "",
                Reward = RewardOf(o["reward"]),
                StartBy = TextOrNull(o["startBy"]) ?? "",
            }).ToList(),
            ServerTime = TextOrNull(body["serverTime"]) ?? "",
        };

        internal static AdTicket TicketOf(JObject body)
        {
            var t = body["ticket"];
            AdTicketState state;
            switch (TextOrNull(t?["state"]))
            {
                case "CLAIMED": state = AdTicketState.Claimed; break;
                case "PAID": state = AdTicketState.Paid; break;
                case "FORFEIT": state = AdTicketState.Forfeit; break;
                case "ISSUED": state = AdTicketState.Issued; break;
                default: state = AdTicketState.Unknown; break;
            }
            return new AdTicket
            {
                TicketId = TextOrNull(t?["ticketId"]) ?? "",
                Placement = TextOrNull(t?["placement"]) ?? "",
                Kind = TextOrNull(t?["kind"]) ?? "",
                State = state,
                Reward = RewardOf(t?["reward"]),
                Ref = TextOrNull(t?["ref"]),
                StartBy = TextOrNull(t?["startBy"]) ?? "",
                PaidAt = TextOrNull(t?["paidAt"]),
            };
        }
    }
}
