using System.Text.Json;
using Microsoft.Extensions.Options;
using Porachki.Api.Infrastructure;

namespace Porachki.Api.Estimates;

/// <summary>
/// Публичното REST API, което използва сайтът app.eop.bg (https://service.eop.bg/api/v1).
/// Не е официално документирано – адресите са взети от заявките на самия сайт.
/// Старата WCF услуга NX1Service.svc вече връща HTTP 401 за всички методи.
/// </summary>
public class EopDocumentClient(HttpClient http, IOptions<EstimateOptions> options, ILogger<EopDocumentClient> log)
{
    private readonly EstimateOptions _opt = options.Value;

    public record EopDocument(int Id, string Name, long Size, bool IsFolder);

    public record EopTender(int TenderId, string? Name, string? Description, decimal? EstimatedValue, List<EopDocument> Documents, List<int> ChildTenderIds);

    public async Task<EopTender> GetTenderAsync(int tenderId, CancellationToken ct)
    {
        using var doc = await CallAsync("PublishedTenders", "GetPublishedTenderDetails",
            new() { ["tenderId"] = tenderId.ToString(), ["ianaTimeZone"] = "Europe/Sofia" }, ct);
        var d = Unwrap(doc.RootElement, "GetPublishedTenderDetails");

        var documents = new List<EopDocument>();
        foreach (var x in d.Prop("TenderDescriptionDocuments").Items())
        {
            var id = (int?)x.Prop("Id").Dec();
            if (id is null) continue;
            if (x.Prop("IsHidden").Str() == "true") continue;
            documents.Add(new EopDocument(
                id.Value,
                x.Prop("Name").Str() ?? $"документ-{id}",
                (long)(x.Prop("Size").Dec() ?? 0),
                x.Prop("IsFolder").Str() == "true"));
        }

        var children = d.Prop("ChildTenders").Items()
            .Select(c => (int?)(c.Prop("TenderId").Dec() ?? c.Prop("Id").Dec()))
            .OfType<int>()
            .Where(id => id != tenderId)
            .Distinct()
            .ToList();

        return new EopTender(tenderId, d.Prop("TenderName").Str(), d.Prop("TenderDescription").Str(),
            d.Prop("EstimatedValue").Dec(), documents, children);
    }

    /// <summary>Сваля документ чрез временен подписан адрес. Връща null, ако е по-голям от лимита.</summary>
    public async Task<byte[]?> DownloadAsync(EopDocument document, long maxBytes, CancellationToken ct)
    {
        using var doc = await CallAsync("DefaultDocument", "GetSignedUrlByDocumentId",
            new() { ["documentId"] = document.Id.ToString() }, ct);
        var signed = Unwrap(doc.RootElement, "GetSignedUrlByDocumentId");
        var url = signed.Prop("Url").Str() ?? throw new InvalidOperationException("ЦАИС ЕОП не върна адрес за сваляне");

        for (var attempt = 1; ; attempt++)
        {
            try { return await DownloadFromUrlAsync(url, maxBytes, ct); }
            catch (Exception ex) when (ex is HttpRequestException or IOException && attempt < 3 && !ct.IsCancellationRequested)
            {
                log.LogWarning("Сваляне на {Name}: {Error}, нов опит", document.Name, ex.InnerException?.Message ?? ex.Message);
                await Task.Delay(TimeSpan.FromSeconds(2 * attempt), ct);
            }
        }
    }

    private async Task<byte[]?> DownloadFromUrlAsync(string url, long maxBytes, CancellationToken ct)
    {
        using var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();
        if (resp.Content.Headers.ContentLength is { } len && len > maxBytes) return null;

        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var ms = new MemoryStream();
        var buffer = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(buffer, ct)) > 0)
        {
            ms.Write(buffer, 0, read);
            if (ms.Length > maxBytes) return null;
        }
        return ms.ToArray();
    }

    private async Task<JsonDocument> CallAsync(string controller, string method, Dictionary<string, string> query, CancellationToken ct)
    {
        var qs = string.Join("&", query.Select(kv => $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value)}"));
        var url = $"{_opt.EopServiceUrl.TrimEnd('/')}/{controller}/{method}?{qs}";
        for (var attempt = 1; ; attempt++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("Origin", _opt.EopAppUrl);
            req.Headers.TryAddWithoutValidation("Referer", _opt.EopAppUrl + "/");
            req.Headers.TryAddWithoutValidation("Accept", "application/json");

            HttpResponseMessage response;
            try { response = await http.SendAsync(req, ct); }
            catch (HttpRequestException ex) when (attempt < 3 && !ct.IsCancellationRequested)
            {
                // ЦАИС ЕОП понякога затваря връзката (connection reset) – нов опит с нова връзка.
                log.LogWarning("ЦАИС ЕОП {Method}: {Error}, нов опит", method, ex.InnerException?.Message ?? ex.Message);
                await Task.Delay(TimeSpan.FromSeconds(2 * attempt), ct);
                continue;
            }
            using var resp = response;
            var code = (int)resp.StatusCode;
            if (resp.IsSuccessStatusCode)
                return await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync(ct), cancellationToken: ct);

            var text = await resp.Content.ReadAsStringAsync(ct);
            if (attempt < 3 && (code == 429 || code >= 500))
            {
                log.LogWarning("ЦАИС ЕОП {Method}: HTTP {Code}, нов опит", method, code);
                await Task.Delay(TimeSpan.FromSeconds(2 * attempt), ct);
                continue;
            }
            throw new HttpRequestException($"ЦАИС ЕОП {method}: HTTP {code} {(text.Length > 300 ? text[..300] : text)}");
        }
    }

    /// <summary>WCF понякога обвива резултата в {"d": …} или {"MethodResult": …}.</summary>
    private static JsonElement Unwrap(JsonElement root, string method)
    {
        if (root.Prop("d") is { } d) root = d;
        if (root.Prop(method + "Result") is { } r) root = r;
        return root;
    }
}
