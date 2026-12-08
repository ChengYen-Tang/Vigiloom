using System.Text;
using Vigiloom.Security.Application.Intelligence.Advisories;

namespace Vigiloom.Security.Tests.Intelligence;

[TestClass]
public sealed class AdvisoryPageStorageTests
{
    [TestMethod]
    public void CompressedAndLegacyPagesReturnTheOriginalBytes()
    {
        byte[] original = Encoding.UTF8.GetBytes("[\"" + new string('a', 10000) + "\"]");
        byte[] stored = AdvisoryPageStorage.Encode(original);
        Assert.IsLessThan(original.Length, stored.Length);
        CollectionAssert.AreEqual(original, AdvisoryPageStorage.Decode(stored));
        CollectionAssert.AreEqual(original, AdvisoryPageStorage.Decode(original));
    }

    [TestMethod]
    public void CorruptedCompressedPageIsRejected()
    {
        Assert.Throws<InvalidDataException>(() => AdvisoryPageStorage.Decode([0x1f, 0x8b, 0x08, 0xff]));
        byte[] valid = AdvisoryPageStorage.Encode(Encoding.UTF8.GetBytes(new string('a', 10000)));
        Assert.Throws<InvalidDataException>(() => AdvisoryPageStorage.Decode(valid[..^4]));
    }

    [TestMethod]
    public void ExpandedPageCannotExceedImportLimit()
    {
        byte[] payload = new byte[AdvisoryClient.MaximumPageBytes + 1];
        Assert.Throws<InvalidDataException>(() => AdvisoryPageStorage.Decode(AdvisoryPageStorage.Encode(payload)));
    }
}
