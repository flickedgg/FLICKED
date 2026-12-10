using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.WebUtilities;

namespace Flicked.Api.Services;

public partial class SteamOpenId(HttpClient http, ILogger<SteamOpenId> log)
{
    private const string SteamLogin = "https://steamcommunity.com/openid/login";

    /* How old a sign-in may be when it reaches us. The browser comes straight
       back from Steam, so a real one is seconds old; the slack is for clocks. */
    private static readonly TimeSpan NonceWindow = TimeSpan.FromMinutes(5);

    public static string BuildLoginUrl(string returnTo, string realm)
    {
        var query = new Dictionary<string, string?>
        {
            ["openid.ns"] = "http://specs.openid.net/auth/2.0",
            ["openid.mode"] = "checkid_setup",
            ["openid.return_to"] = returnTo,
            ["openid.realm"] = realm,
            ["openid.identity"] = "http://specs.openid.net/auth/2.0/identifier_select",
            ["openid.claimed_id"] = "http://specs.openid.net/auth/2.0/identifier_select",
        };
        return QueryHelpers.AddQueryString(SteamLogin, query);
    }

    /* `callback` is the address this request was meant to arrive at - our public
       URL and the callback's path, no query - built from Steam:PublicUrl exactly
       as the login endpoint built it, never from Request.Host: behind Caddy or
       nginx the host this app sees need not be the one the browser used, and
       ForwardedHeaders here only fixes up the scheme, not the host. */
    public async Task<string?> VerifyAsync(IQueryCollection query, string callback, CancellationToken ct)
    {
        var form = query
            .Where(p => p.Key.StartsWith("openid.", StringComparison.Ordinal))
            .ToDictionary(p => p.Key, p => p.Value.ToString());

        if (form.Count == 0) return null;

        if (Refuse(query, callback, DateTimeOffset.UtcNow) is { } reason)
        {
            // our own wording only: every value in this request is the sender's
            log.LogWarning("Refused a Steam sign-in before asking Steam: {Reason}", reason);
            return null;
        }

        form["openid.mode"] = "check_authentication";

        HttpResponseMessage response;
        try
        {
            response = await http.PostAsync(SteamLogin, new FormUrlEncodedContent(form), ct);
        }
        catch (HttpRequestException e)
        {
            log.LogWarning(e, "Could not reach Steam to verify a sign-in");
            return null;
        }

        if (!response.IsSuccessStatusCode) return null;

        var body = await response.Content.ReadAsStringAsync(ct);
        if (!body.Contains("is_valid:true", StringComparison.Ordinal))
        {
            log.LogWarning("Steam rejected an OpenID assertion");
            return null;
        }

        var claimedId = query["openid.claimed_id"].ToString();
        var match = SteamIdPattern().Match(claimedId);
        return match.Success ? match.Groups[1].Value : null;
    }

    /* Was this assertion issued to FLICKED, for this request? Null if so,
       otherwise why not.

       check_authentication only tells us Steam signed it. Steam signs one for any
       site with a "Sign in through Steam" button, so without these checks a site
       the victim signed in to could hand their assertion to our callback, with
       its own launcher port on the end, and walk off as them (OpenID 2.0 §11). */
    public static string? Refuse(IQueryCollection query, string callback, DateTimeOffset now)
    {
        string Get(string key) => query[key].ToString();

        if (Get("openid.op_endpoint") != SteamLogin) return "not issued by Steam's endpoint";

        // identifier_select at login, so Steam fills both in; they must agree
        if (Get("openid.claimed_id") != Get("openid.identity")) return "claimed_id and identity differ";

        // a field Steam did not sign is one anybody could have edited
        var signed = Get("openid.signed").Split(',');
        if (new[] { "op_endpoint", "claimed_id", "identity", "return_to", "response_nonce" }
                .Any(f => !signed.Contains(f)))
            return "a required field is not signed";

        if (!Uri.TryCreate(Get("openid.return_to"), UriKind.Absolute, out var returnTo)) return "no return_to";
        var expected = new Uri(callback);

        // scheme, host, port and path: Uri settles case and default ports
        if (returnTo.Scheme != expected.Scheme
            || !string.Equals(returnTo.Host, expected.Host, StringComparison.OrdinalIgnoreCase)
            || returnTo.Port != expected.Port
            || returnTo.AbsolutePath != expected.AbsolutePath)
            return "return_to is not this callback";

        /* Its query against ours, both ways. §11.1 only asks that return_to's
           parameters be present here; the other direction is ours, because
           Steam appends nothing but openid.* to return_to, so anything else in
           this request (a launcher port, say) was added after Steam signed it. */
        var signedParams = QueryHelpers.ParseQuery(returnTo.Query);
        var ours = query.Where(p => !p.Key.StartsWith("openid.", StringComparison.Ordinal)).ToList();
        if (ours.Count != signedParams.Count
            || ours.Any(p => !signedParams.TryGetValue(p.Key, out var v) || v != p.Value))
            return "the query does not match return_to";

        /* Replaying the same assertion to us twice. Steam is said to consume a
           nonce in check_authentication, but that is not documented, so this does
           not lean on it. The nonce starts with the UTC time Steam issued it
           (§10.1) and is signed, so a stale one is refused here; a replay inside
           the window is left to Steam. Storing every nonce seen would close that
           too, at the cost of a table, and with return_to bound to us the
           assertion would have to leak from the victim's own browser first. */
        var nonce = Get("openid.response_nonce");
        if (nonce.Length < 20
            || !DateTimeOffset.TryParseExact(nonce[..20], "yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture,
                                             DateTimeStyles.AssumeUniversal, out var issued)
            || (now - issued).Duration() > NonceWindow)
            return "response_nonce is missing or outside the time window";

        return null;
    }

    [GeneratedRegex(@"^https?://steamcommunity\.com/openid/id/(\d{17})$")]
    private static partial Regex SteamIdPattern();
}
