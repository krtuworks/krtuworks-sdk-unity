#nullable enable
using System;
using System.Linq;
using Krtuworks.Unity;
using NUnit.Framework;

namespace Krtuworks.Tests
{
    /// <summary>Every kind of screen has a view: a kind that has none would fail only when a player first sees it.</summary>
    public class UiScreenViewTests
    {
        [Test]
        public void EveryScreenKindHasAView()
        {
            var missing = Enum.GetValues(typeof(UiScreenKind)).Cast<UiScreenKind>().Where(kind => !KrtuworksUiScreens.Views.ContainsKey(kind)).ToList();
            Assert.That(missing, Is.Empty);
            Assert.That(KrtuworksUiScreens.Views.Keys.Except(Enum.GetValues(typeof(UiScreenKind)).Cast<UiScreenKind>()), Is.Empty, "and no view is for a kind that is gone");
        }
    }
}
