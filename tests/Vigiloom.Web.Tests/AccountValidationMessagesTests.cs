extern alias IdentityHost;

using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using IdentityHost::Vigiloom.Identity.Application;
using Vigiloom.Contracts.Identity;
using Vigiloom.Web.Authentication;
using Vigiloom.Web.Components.Account;

namespace Vigiloom.Web.Tests;

[TestClass]
public sealed class AccountValidationMessagesTests
{
    [TestMethod]
    [DataRow("en", "The username is already in use.")]
    [DataRow("zh-Hant", "帳號已存在。")]
    [DataRow("zh-Hans", "账号已存在。")]
    public void LocalizesIdentityErrorsAfterTransport(string culture, string expected)
    {
        CultureInfo previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
            using ServiceProvider services = new ServiceCollection().AddLogging().AddLocalization().BuildServiceProvider();
            IStringLocalizer<SetupText> text = services.GetRequiredService<IStringLocalizer<SetupText>>();
            AccountOperationResult? original = new(AccountOperationStatus.ValidationFailed,
                ["Original service message"], ["DuplicateUserName"]);
            AccountOperationResult received = JsonSerializer.Deserialize<AccountOperationResult>(JsonSerializer.Serialize(original))!;
            Assert.AreEqual(expected, AccountOperationMessages.DescribeValidation(received, text));
            Assert.AreEqual("Original service message", AccountOperationMessages.DescribeValidation(received with { ErrorCodes = null }, text));
        }
        finally { CultureInfo.CurrentUICulture = previous; }
    }
}
