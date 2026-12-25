using System.Text;
using IdentityService.Models;
using IdentityService.Pages.Account;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace IdentityService.UnitTests;

/// <summary>
/// Confirming an email must lead back to a session that knows about it: the confirmation page's
/// Continue link goes through the web app's sign-in route, and the webapp client re-reads claims
/// on token refresh instead of replaying the ones captured at sign-in.
/// </summary>
public class ConfirmEmailPageTests
{
    private readonly UserManager<ApplicationUser> _userManager =
        TestIdentityFactory.CreateUserManager(new InMemoryUserStore());

    private readonly IConfiguration _configuration = new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?> { ["Clients:WebApp:BaseUrl"] = "https://app.example.test/" })
        .Build();

    private ConfirmEmailModel BuildPageModel() =>
        new(_userManager, _configuration, NullLogger<ConfirmEmailModel>.Instance);

    private async Task<ApplicationUser> CreateUserAsync()
    {
        var user = new ApplicationUser { UserName = "carol", Email = "carol@example.com" };
        Assert.True((await _userManager.CreateAsync(user, "Pass123$")).Succeeded);
        return user;
    }

    [Fact]
    public async Task OnGetAsync_ValidLink_ConfirmsEmailAndContinuesThroughWebAppSignIn()
    {
        var user = await CreateUserAsync();
        var token = await _userManager.GenerateEmailConfirmationTokenAsync(user);
        var page = BuildPageModel();

        await page.OnGetAsync(user.Id, WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(token)));

        Assert.True(page.Succeeded);
        Assert.True(user.EmailConfirmed);
        Assert.Equal("https://app.example.test/auth/signin?callbackUrl=%2F", page.ContinueUrl);
    }

    [Fact]
    public async Task OnGetAsync_InvalidToken_DoesNotConfirmEmail()
    {
        var user = await CreateUserAsync();
        var page = BuildPageModel();

        await page.OnGetAsync(user.Id, WebEncoders.Base64UrlEncode("wrong"u8.ToArray()));

        Assert.False(page.Succeeded);
        Assert.False(user.EmailConfirmed);
        Assert.NotNull(page.ErrorMessage);
    }

    [Fact]
    public void WebAppClient_ReReadsClaimsOnRefresh()
    {
        var client = Config.GetClients(_configuration, isDevelopment: false).Single(c => c.ClientId == "webapp");

        Assert.True(client.UpdateAccessTokenClaimsOnRefresh);
    }
}
