namespace Vigiloom.Contracts.Tests;

[TestClass]
public sealed class TextValidationTests
{
    [TestMethod]
    [DataRow(3)]
    [DataRow(23)]
    [DataRow(24)]
    [DataRow(129)]
    public void ContainsControlMatchesUnicodeClassification(int length)
    {
        Span<char> sample = stackalloc char[length];
        sample.Fill('測');
        for (int code = char.MinValue; code <= char.MaxValue; code++)
        {
            int index = code % length;
            sample[index] = (char)code;
            Assert.AreEqual(char.IsControl((char)code), TextValidation.ContainsControl(sample));
            sample[index] = '測';
        }
    }

    [TestMethod]
    public void AbsentOptionalTextAndEmptyTextHaveNoControlCharacters()
    {
        string? optional = null;
        Assert.IsFalse(TextValidation.ContainsControl(optional));
        Assert.IsFalse(TextValidation.ContainsControl(""));
    }
}
