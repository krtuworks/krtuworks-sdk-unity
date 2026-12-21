#nullable enable
using System.Collections.Generic;

namespace Krtuworks
{
    /// <summary>What the player may choose once the extra days of an ordered order passed.</summary>
    public static class OrderedChoices
    {
        public const string Wait = "WAIT";
        public const string Refund = "REFUND";
        public static readonly string[] All = { Wait, Refund };
    }

    /// <summary>The records of the store's refund sheet a game reports; the game opens the sheet itself.</summary>
    public static class RefundPageEvents
    {
        public const string Opened = "OPENED";
        public const string Submitted = "SUBMITTED";
        public const string Canceled = "CANCELED";
        public static readonly string[] All = { Opened, Submitted, Canceled };
    }

    /// <summary>Where the player asks the store for the money, for a store where the server cannot refund.</summary>
    public sealed class OrderedRefundPage
    {
        public string Way = "";
        public string? PageUrl;
    }

    /// <summary>
    /// A product prepared by hand after it is paid. The axes (<see cref="Payment"/>, <see cref="Right"/>, <see cref="Preparation"/>,
    /// <see cref="Stage"/>, <see cref="Publish"/>) hold the server's own words: a value this SDK does not know stays as the server sent it.
    /// </summary>
    public sealed class OrderedOrder
    {
        public string Id = "";
        public string PurchaseId = "";
        /// <summary>Set on the list; the answers of a choice, a consent and a page record leave it out.</summary>
        public string? AppId;
        public string? Environment;
        public string ProductKey = "";
        public string Payment = "";
        public string Right = "";
        public string Preparation = "";
        public string? Stage;
        public string Publish = "";
        /// <summary>The day (YYYY-MM-DD) the order is promised by; the extra days once the promise is missed.</summary>
        public string? ReadyOn;
        public string? EstimatedReady;
        public string? Choice;
        /// <summary>What the player may choose now; empty when nothing is open.</summary>
        public List<string> Choices = new List<string>();
        public OrderedRefundPage? RefundPage;
        /// <summary>Whether the player allowed the store to be told the order was not delivered; null where the store does not ask.</summary>
        public bool? RefundConsent;
        public string? RejectReason;
    }

    /// <summary>The answer of a choice or a consent: whether it changed the order, and the order as it is now.</summary>
    public sealed class OrderedChange
    {
        public bool Changed;
        public OrderedOrder Order = new OrderedOrder();
    }
}
