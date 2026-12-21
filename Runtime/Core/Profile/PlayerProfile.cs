#nullable enable
using System.Collections.Generic;
using Newtonsoft.Json.Linq;

namespace Krtuworks
{
    public sealed class PlayerProfile
    {
        public Dictionary<string, JToken> Fields = new Dictionary<string, JToken>();
        public string? UpdatedAt;
    }
}
