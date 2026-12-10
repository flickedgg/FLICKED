using System.Net;
using Flicked.Api.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Logging.Abstractions;

namespace Flicked.Api.Tests;

/* A Steam sign-in has to have been issued to us.

   Steam's check_authentication says only that Steam signed an assertion, and
   Steam signs one for every site with a "Sign in through Steam" button. So the
   attack is a site the victim signed in to forwarding the victim's assertion to
   our callback with its own launcher port on the end. Steam would say yes to
   that, every time.

   That is why the Steam here always says yes. Whatever these tests see refused
   was refused by FLICKED, before Steam was asked anything. */
public class SteamOpenIdTests
{
    private const string Api = "https://flicked.test";
    private const string Launcher = Api + "/auth/steam/callback";
    private const string Web = Api + "/auth/web/callback";
    private const string SteamId = "76561197960287930";

    /// A Steam that says every assertion is valid, and counts how often it was asked.
    private class YesSteam : HttpMessageHandler
    {
        public int Calls;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("ns:http://specs.openid.net/auth/2.0\nis_valid:true\n"),
            });
        }
    }

    /* The callback the browser arrives at: return_to with Steam's answer on the
       end, which is how Steam builds the redirect. `edit` changes the assertion
       before it is put together, `arrivedAt` is the URL it was then sent to if
       not return_to itself. */
    private static IQueryCollection Assertion(string returnTo, Action<Dictionary<string, string>>? edit = null,
                                              string? arrivedAt = null)
    {
        var claimed = $"https://steamcommunity.com/openid/id/{SteamId}";
        var fields = new Dictionary<string, string>
        {
            ["openid.ns"] = "http://specs.openid.net/auth/2.0",
            ["openid.mode"] = "id_res",
            ["openid.op_endpoint"] = "https://steamcommunity.com/openid/login",
            ["openid.claimed_id"] = claimed,
            ["openid.identity"] = claimed,
            ["openid.return_to"] = returnTo,
            ["openid.response_nonce"] = $"{DateTimeOffset.UtcNow:yyyy-MM-dd'T'HH:mm:ss'Z'}abcDEF123=",
            ["openid.assoc_handle"] = "1234567890",
            ["openid.signed"] = "signed,op_endpoint,claimed_id,identity,return_to,response_nonce,assoc_handle",
            ["openid.sig"] = "c2lnbmF0dXJl",
        };
        edit?.Invoke(fields);

        var url = QueryHelpers.AddQueryString(arrivedAt ?? returnTo, fields!);
        return new QueryCollection(QueryHelpers.ParseQuery(new Uri(url).Query));
    }

    private static async Task<(string? SteamId, int SteamCalls)> Verify(IQueryCollection query, string callback)
    {
        var steam = new YesSteam();
        var openId = new SteamOpenId(new HttpClient(steam), NullLogger<SteamOpenId>.Instance);
        var id = await openId.VerifyAsync(query, callback, CancellationToken.None);
        return (id, steam.Calls);
    }

    [Theory]
    [InlineData(Launcher + "?port=1421", Launcher)]
    [InlineData(Web + "?returnTo=%2Fservers", Web)]
    [InlineData(Web + "?returnTo=%2F", Web)]
    public async Task A_sign_in_issued_for_our_callback_is_accepted(string returnTo, string callback)
    {
        var (id, calls) = await Verify(Assertion(returnTo), callback);

        Assert.Equal(SteamId, id);
        Assert.Equal(1, calls);
    }

    /* The attack itself. The victim signed in at another site; that site sends
       the victim's assertion to our callback, with its own port. */
    [Theory]
    [InlineData("https://evil.example/steam/return")]
    [InlineData("https://evil.example/auth/steam/callback?port=1421")]
    // our path on somebody else's host, and our host with the wrong scheme
    [InlineData("http://flicked.test/auth/steam/callback?port=1421")]
    [InlineData("https://flicked.test:8443/auth/steam/callback?port=1421")]
    // the other callback: a dashboard sign-in is not a launcher sign-in
    [InlineData(Web + "?returnTo=%2F")]
    public async Task An_assertion_issued_for_somewhere_else_is_refused_without_asking_steam(string returnTo)
    {
        var replayed = Assertion(returnTo, arrivedAt: Launcher + "?port=1421");

        Assert.Equal((null, 0), await Verify(replayed, Launcher));
    }

    /* Signed for us, then edited on the way. The port is where the login code
       goes, so changing it is the whole of the launcher attack. */
    [Theory]
    [InlineData(Launcher + "?port=1421", Launcher + "?port=31337")]
    [InlineData(Launcher + "?port=1421", Launcher + "?port=1421&port=31337")]
    // a port added to a return_to that had none
    [InlineData(Launcher, Launcher + "?port=31337")]
    [InlineData(Web + "?returnTo=%2F", Web + "?returnTo=%2Fadmin")]
    public async Task A_query_that_differs_from_the_signed_return_to_is_refused(string returnTo, string arrivedAt)
    {
        var callback = new Uri(arrivedAt).GetLeftPart(UriPartial.Path);

        Assert.Equal((null, 0), await Verify(Assertion(returnTo, arrivedAt: arrivedAt), callback));
    }

    [Fact]
    public async Task An_assertion_from_another_provider_is_refused() =>
        Assert.Equal((null, 0), await Verify(
            Assertion(Launcher + "?port=1421", f => f["openid.op_endpoint"] = "https://evil.example/openid/login"),
            Launcher));

    [Fact]
    public async Task A_claimed_id_that_is_not_the_identity_is_refused() =>
        Assert.Equal((null, 0), await Verify(
            Assertion(Launcher + "?port=1421",
                      f => f["openid.claimed_id"] = "https://steamcommunity.com/openid/id/76561197960287931"),
            Launcher));

    [Theory]
    [InlineData("op_endpoint")]
    [InlineData("claimed_id")]
    [InlineData("identity")]
    [InlineData("return_to")]
    [InlineData("response_nonce")]
    public async Task An_assertion_that_leaves_a_field_unsigned_is_refused(string field) =>
        Assert.Equal((null, 0), await Verify(
            Assertion(Launcher + "?port=1421", f => f["openid.signed"] = string.Join(',',
                f["openid.signed"].Split(',').Where(s => s != field))),
            Launcher));

    [Theory]
    [InlineData(-10)]          // an old assertion, replayed
    [InlineData(10)]           // from a clock far ahead of ours
    public async Task An_assertion_outside_the_nonce_window_is_refused(int minutes) =>
        Assert.Equal((null, 0), await Verify(
            Assertion(Launcher + "?port=1421", f => f["openid.response_nonce"] =
                $"{DateTimeOffset.UtcNow.AddMinutes(minutes):yyyy-MM-dd'T'HH:mm:ss'Z'}abc"),
            Launcher));

    [Theory]
    [InlineData("")]
    [InlineData("not-a-time")]
    public async Task An_assertion_without_a_readable_nonce_is_refused(string nonce) =>
        Assert.Equal((null, 0), await Verify(
            Assertion(Launcher + "?port=1421", f => f["openid.response_nonce"] = nonce),
            Launcher));
}
