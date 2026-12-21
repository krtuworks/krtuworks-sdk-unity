#nullable enable
using System.IO;
using Krtuworks.EditorTools;
using NUnit.Framework;

namespace Krtuworks.Tests
{
    public class LinkerTests
    {
        [Test]
        public void TheLinkerGetsTheSdksLinkXml()
        {
            var path = new KrtuworksLinker().GenerateAdditionalLinkXmlFile(null!, null!);
            Assert.That(File.Exists(path), path);
            StringAssert.Contains("Krtuworks.Sdk", File.ReadAllText(path));
        }
    }
}
