using HexaEight.NhiHost;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;

namespace NhiApp;

/// <summary>
/// THE FIXED ROUTES, under /nhi (host.json routePrefix): on Azure Functions the site ROOT is answered by the platform
/// itself (GET and POST "/" return 204 without reaching the app), so the NHI's address is https://&lt;site&gt;/nhi and
/// every route below is relative to it. Same contract on every HexaEight NHI.
///   GET     /?api=resourceinfo  -> this NHI's name (plain text; empty before setup)
///   GET     /setup              -> {setup_public_key, fingerprint} only; 404 once set up (unless NHI_SETUP_OPEN=true)
///   POST    /setup              -> {sealed}: the credential sealed in the owner's browser to this NHI's setup key
///   POST    /setup/check        -> {email, reach} -> {match}: yes/no pre-check before credits move (rate limited)
///   OPTIONS /setup[/check]      -> CORS preflight (only NHI_SETUP_ORIGIN)
///   POST    /                   -> DDE {from, email?, msg}; inside: heia-service/1 {op: describe|search, name?, query?, topK?}
/// </summary>
public sealed class NhiRoutes(NhiSetup setup, NhiService service)
{
    // ROUTES "" DO NOT MEAN THE ROOT on Azure Functions: an empty Route falls back to the FUNCTION NAME (/nhi/dde,
    // /nhi/resourceinfo). So the NHI's own address (/nhi) is taken with a catch-all, and anything below it that is not
    // one of the literal routes (setup, setup/check) answers 404.
    // 2026-11-26: Azure does NOT guarantee that a literal route wins over a catch-all (seen on a new Flex app: every
    // /nhi/setup request reached the catch-all). So the catch-alls hand the setup addresses to the same code.
    [Function("resourceinfo")]
    public async Task<IActionResult> Info([HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "{*rest}")] HttpRequest r, string? rest)
    {
        string sub = rest?.Trim('/') ?? "";
        if (sub.Equals("setup", StringComparison.OrdinalIgnoreCase)) return await Setup(r);
        if (sub.Length > 0) return new NotFoundResult();
        return r.Query["api"] == "resourceinfo" ? Text(await service.NameAsync(r.HttpContext.RequestAborted)) : new NoContentResult();
    }

    // /setup says nothing about the NHI (only its setup key) and only while setup is open (not yet set up, or re-opened
    // by the owner with NHI_SETUP_OPEN=true). Otherwise every /setup route answers 404 like any unknown address.
    [Function("setup")]
    public async Task<IActionResult> Setup([HttpTrigger(AuthorizationLevel.Anonymous, "get", "post", "options", Route = "setup")] HttpRequest r)
    {
        var ct = r.HttpContext.RequestAborted;
        if (!await setup.SetupAvailableAsync(ct)) return new NotFoundResult();
        bool allowed = Cors(r);
        if (HttpMethods.IsOptions(r.Method)) return new StatusCodeResult(allowed ? 204 : 403);
        if (HttpMethods.IsGet(r.Method))
            return await setup.StatusJsonAsync(ct) is { } s ? Json(200, s) : new NotFoundResult();

        // A browser always sends Origin on a cross-site POST; only the setup page's origin may hand over a credential.
        if (!allowed) return new StatusCodeResult(403);
        var (status, json) = await setup.AcceptAsync(await Body(r), ct);
        return status == 404 ? new NotFoundResult() : Json(status, json);
    }

    [Function("setupcheck")]
    public async Task<IActionResult> SetupCheck([HttpTrigger(AuthorizationLevel.Anonymous, "post", "options", Route = "setup/check")] HttpRequest r)
    {
        var ct = r.HttpContext.RequestAborted;
        if (!await setup.SetupAvailableAsync(ct)) return new NotFoundResult();
        bool allowed = Cors(r);
        if (HttpMethods.IsOptions(r.Method)) return new StatusCodeResult(allowed ? 204 : 403);
        if (!allowed) return new StatusCodeResult(403);
        var (status, json) = await setup.CheckAsync(await Body(r), CallerIp(r), ct);
        return status == 404 ? new NotFoundResult() : Json(status, json);
    }

    private bool Cors(HttpRequest r)
    {
        string origin = r.Headers.Origin.ToString();
        bool allowed = origin.Length > 0 && string.Equals(origin.TrimEnd('/'), setup.SetupOrigin, StringComparison.OrdinalIgnoreCase);
        if (allowed)
        {
            var h = r.HttpContext.Response.Headers;
            h["Access-Control-Allow-Origin"] = setup.SetupOrigin;
            h["Access-Control-Allow-Methods"] = "GET, POST, OPTIONS";
            h["Access-Control-Allow-Headers"] = "Content-Type";
            h["Vary"] = "Origin";
        }
        return allowed;
    }

    private static async Task<string> Body(HttpRequest r)
    {
        using var sr = new StreamReader(r.Body);
        return await sr.ReadToEndAsync(r.HttpContext.RequestAborted);
    }

    // Azure's front end puts the real caller first in X-Forwarded-For (address:port).
    private static string CallerIp(HttpRequest r)
    {
        string xff = r.Headers["X-Forwarded-For"].ToString();
        string first = xff.Split(',')[0].Trim();
        if (first.Length == 0) return r.HttpContext.Connection.RemoteIpAddress?.ToString() ?? "-";
        int colon = first.LastIndexOf(':');
        return colon > 0 && first.Count(c => c == ':') == 1 ? first[..colon] : first;
    }

    [Function("dde")]
    public async Task<IActionResult> Dde([HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "{*rest}")] HttpRequest r, string? rest)
    {
        string sub = rest?.Trim('/') ?? "";
        if (sub.Equals("setup", StringComparison.OrdinalIgnoreCase)) return await Setup(r);
        if (sub.Equals("setup/check", StringComparison.OrdinalIgnoreCase)) return await SetupCheck(r);
        if (sub.Length > 0) return new NotFoundResult();
        var (status, type, body) = await service.HandleAsync(r.Body, CallerIp(r), r.HttpContext.RequestAborted);
        return new ContentResult { Content = body, ContentType = type, StatusCode = status };
    }

    private static ContentResult Text(string s) => new() { Content = s, ContentType = "text/plain" };
    private static ContentResult Json(int status, string s) => new() { Content = s, ContentType = "application/json", StatusCode = status };
}
