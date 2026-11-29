using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Azure.Core;
using Azure.Identity;
using HexaEight.NhiHost;

namespace NhiApp;

/// <summary>
/// The IP block for an Azure Function NHI (2026-11-17): DENY rules in the Function App's own access restrictions, so
/// Azure drops a blocked IP before the NHI's code runs (not billed). DEFAULT ON; the owner can switch it off
/// (nhi-admin/1 ip_auto, or NHI_IP_BLOCK=off at deploy). The deploy grants the app's identity a custom role on THIS app
/// only: Microsoft.Web/sites/config read + write (in Azure that also covers the app's other settings; the code only ever
/// touches rules named nhi-block-*). Every block ends after at most 24 h, so the list stays small.
///
/// Settings: NHI_ARM_SITE_ID (/subscriptions/.../resourceGroups/.../providers/Microsoft.Web/sites/&lt;app&gt;),
///           NHI_IP_BLOCK (on | off; default on).
/// </summary>
public sealed class AzureIpBlocker : IIpBlocker
{
    private const string Api = "2023-12-01";
    private const string Prefix = "nhi-block-";
    private readonly string _siteId = (Environment.GetEnvironmentVariable("NHI_ARM_SITE_ID") ?? "").Trim().TrimEnd('/');
    private readonly bool _off = string.Equals(Environment.GetEnvironmentVariable("NHI_IP_BLOCK"), "off", StringComparison.OrdinalIgnoreCase);
    private readonly TokenCredential _cred = new DefaultAzureCredential();
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };
    private readonly SemaphoreSlim _gate = new(1, 1);
    private (DateTime At, string? Why) _avail = (DateTime.MinValue, null);

    public string Describe => "Azure access restrictions on " + (_siteId.Length > 0 ? _siteId[(_siteId.LastIndexOf('/') + 1)..] : "(not configured)");

    public async Task<string?> UnavailableAsync(CancellationToken ct)
    {
        if (_off) return "switched off for this NHI (NHI_IP_BLOCK=off)";
        if (!_siteId.StartsWith("/subscriptions/", StringComparison.Ordinal)) return "not configured (NHI_ARM_SITE_ID)";
        if (DateTime.UtcNow - _avail.At < TimeSpan.FromMinutes(10)) return _avail.Why;
        string? why;
        try { await GetWebConfigAsync(ct).ConfigureAwait(false); why = null; }
        catch (HttpRequestException e) when (e.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
        { why = "permission not granted to this NHI"; }
        catch (Exception e) { why = "Azure not reachable (" + e.GetType().Name + ")"; }
        _avail = (DateTime.UtcNow, why);
        return why;
    }

    public async Task<IReadOnlyList<(string Ip, DateTimeOffset Until)>> ListAsync(CancellationToken ct)
    {
        var outp = new List<(string, DateTimeOffset)>();
        foreach (var r in Rules(await GetWebConfigAsync(ct).ConfigureAwait(false)))
            if (Ours(r, out var ip, out var until)) outp.Add((ip, until));
        return outp;
    }

    public Task BlockAsync(string ip, TimeSpan duration, CancellationToken ct) =>
        ChangeAsync(rules =>
        {
            rules.RemoveAll(r => Ours(r, out var rip, out _) && rip == ip);
            long until = DateTimeOffset.UtcNow.Add(duration).ToUnixTimeSeconds();
            rules.Add(new JsonObject
            {
                ["ipAddress"] = ip + (ip.Contains(':') ? "/128" : "/32"),
                ["action"] = "Deny", ["priority"] = 100, ["tag"] = "Default",
                ["name"] = Prefix + until,
                ["description"] = "Blocked by the NHI until " + DateTimeOffset.FromUnixTimeSeconds(until).ToString("u"),
            });
            return 1;
        }, ct);

    public Task UnblockAsync(string ip, CancellationToken ct) =>
        ChangeAsync(rules => rules.RemoveAll(r => Ours(r, out var rip, out _) && rip == ip), ct);

    public async Task<int> ExpireAsync(CancellationToken ct)
    {
        if (await UnavailableAsync(ct).ConfigureAwait(false) is not null) return 0;
        var now = DateTimeOffset.UtcNow;
        int removed = 0;
        await ChangeAsync(rules => removed = rules.RemoveAll(r => Ours(r, out _, out var until) && until <= now), ct).ConfigureAwait(false);
        return removed;
    }

    public string ManualHint(string ip)
    {
        string rg = Part("resourceGroups"), app = _siteId[(_siteId.LastIndexOf('/') + 1)..];
        return $"az functionapp config access-restriction add -g {rg} -n {app} --rule-name {Prefix}manual --action Deny " +
               $"--ip-address {ip}{(ip.Contains(':') ? "/128" : "/32")} --priority 100";
    }

    // ─── ARM ───

    /// <summary>Read the rules, let <paramref name="edit"/> change them, write them back only if something changed.</summary>
    private async Task ChangeAsync(Func<List<JsonObject>, int> edit, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var rules = Rules(await GetWebConfigAsync(ct).ConfigureAwait(false));
            if (edit(rules) == 0) return;
            var arr = new JsonArray();
            foreach (var r in rules) arr.Add(r.DeepClone());
            var body = new JsonObject
            {
                ["properties"] = new JsonObject { ["ipSecurityRestrictions"] = arr, ["ipSecurityRestrictionsDefaultAction"] = "Allow" },
            };
            await SendAsync(HttpMethod.Patch, body.ToJsonString(), ct).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    private async Task<JsonObject> GetWebConfigAsync(CancellationToken ct) =>
        JsonNode.Parse(await SendAsync(HttpMethod.Get, null, ct).ConfigureAwait(false)) as JsonObject ?? new JsonObject();

    private async Task<string> SendAsync(HttpMethod method, string? json, CancellationToken ct)
    {
        var token = await _cred.GetTokenAsync(new TokenRequestContext(["https://management.azure.com/.default"]), ct).ConfigureAwait(false);
        using var req = new HttpRequestMessage(method, $"https://management.azure.com{_siteId}/config/web?api-version={Api}");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);
        if (json is not null) req.Content = new StringContent(json, Encoding.UTF8, "application/json");
        using var resp = await Http.SendAsync(req, ct).ConfigureAwait(false);
        string text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) throw new HttpRequestException($"ARM {(int)resp.StatusCode}", null, resp.StatusCode);
        return text;
    }

    /// <summary>The app's rules, without Azure's implicit "Allow all" (it is not a real rule and is not sent back).</summary>
    private static List<JsonObject> Rules(JsonObject webConfig)
    {
        var list = new List<JsonObject>();
        if (webConfig["properties"]?["ipSecurityRestrictions"] is JsonArray a)
            foreach (var n in a)
                if (n is JsonObject r && !(r["ipAddress"]?.ToString() == "Any" && r["action"]?.ToString() == "Allow"))
                    list.Add(r.DeepClone().AsObject());
        return list;
    }

    private static bool Ours(JsonObject r, out string ip, out DateTimeOffset until)
    {
        ip = ""; until = DateTimeOffset.MinValue;
        string name = r["name"]?.ToString() ?? "";
        if (!name.StartsWith(Prefix, StringComparison.Ordinal) || !long.TryParse(name[Prefix.Length..], out var u)) return false;
        until = DateTimeOffset.FromUnixTimeSeconds(u);
        string a = r["ipAddress"]?.ToString() ?? "";
        int slash = a.IndexOf('/');
        ip = slash > 0 ? a[..slash] : a;
        return true;
    }

    private string Part(string key)
    {
        var p = _siteId.Split('/');
        int i = Array.FindIndex(p, s => s.Equals(key, StringComparison.OrdinalIgnoreCase));
        return i >= 0 && i + 1 < p.Length ? p[i + 1] : "";
    }
}
