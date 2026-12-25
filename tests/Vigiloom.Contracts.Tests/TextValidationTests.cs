namespace Vigiloom.Contracts.Tests;

[TestClass]
public sealed class TextValidationTests
{
    [TestMethod]
    public void ContainsControlMatchesUnicodeClassification()
    {
        Span<char> sample = stackalloc char[3] { 'a', ' ', '測' };
        for (int code = char.MinValue; code <= char.MaxValue; code++)
        {
            sample[1] = (char)code;
            Assert.AreEqual(char.IsControl((char)code), TextValidation.ContainsControl(sample));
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
