using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Catalog.Contracts;

namespace Catalog.Intelligence;

// Capture the reviewed model's entire route inventory and the effective controls on this key.
public sealed record RouterControls(string Model, string[] Endpoints, string DataRegion, bool SharedOnly,
    string KeySha256, long AccountLimitMicros, int PromptTokenBound, decimal PromptPerMillion,
    decimal CompletionPerMillion);

public sealed record RouterApproval(string Region, string Model, string Endpoint, string ProviderName,
    bool RegionalProcessing, bool ZdrOnly, bool StrictOutput, long MaximumMicros, DateTimeOffset ValidUntil,
    RouterControls Controls);

public sealed class OpenRouterProvider : IResearchProvider, IDisposable
{
    private const int CompletionLimit = 128;
    private readonly HttpClient http;
    private readonly RouterApproval approval;
    private readonly TimeProvider time;
    private readonly string token;
    public string Route => "openrouter";

    public OpenRouterProvider(RouterApproval approval, string token) : this(approval, token, TimeProvider.System,
        new SocketsHttpHandler { AllowAutoRedirect=false, UseCookies=false, UseProxy=false,
            ConnectTimeout=TimeSpan.FromSeconds(5), PooledConnectionLifetime=TimeSpan.FromMinutes(5) }) { }

    internal OpenRouterProvider(RouterApproval approval, string token, TimeProvider time, HttpMessageHandler handler)
    {
        this.approval = approval.Controls?.Endpoints is { } entries
            ? approval with { Controls=approval.Controls with { Endpoints=[.. entries] } } : approval;
        this.time = time;
        this.token = token;
        http = new HttpClient(handler) { Timeout=TimeSpan.FromSeconds(55), MaxResponseContentBufferSize=65536 };
    }

    private static bool Key(string? value) => value is { Length: > 0 and <= 128 } &&
        value.Split('/').All(part=>part.Length>0 && char.IsAsciiLetterOrDigit(part[0]) &&
            part.All(c=>char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_'));

    private bool ReviewedRoute()
    {
        var control=approval.Controls;
        if (control is not { SharedOnly:true, Endpoints.Length: > 0 and <= 1024 } ||
            control.Model!=approval.Model || control.DataRegion!=(approval.Region=="eu" ? "europe" : "us") ||
            control.KeySha256!=Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token))) ||
            !Key(approval.Endpoint) || !approval.Endpoint.Contains('/') || !control.Endpoints.All(Key)) return false;
        // A variant may itself be a prefix for endpoints in several regions.
        return control.Endpoints.Count(s=>s==approval.Endpoint)==1 &&
            !control.Endpoints.Any(s=>s.StartsWith(approval.Endpoint+"/",StringComparison.OrdinalIgnoreCase));
    }

    private bool ReviewedPrice()
    {
        var limit=approval.Controls;
        // USD per million tokens equals microdollars per token. Reject any fixed request fee.
        return limit.AccountLimitMicros>=approval.MaximumMicros && limit.PromptTokenBound is > 0 and <= 1000000 &&
            limit.PromptPerMillion is > 0 and <= 1000000 && limit.CompletionPerMillion is > 0 and <= 1000000 &&
            decimal.Ceiling(limit.PromptPerMillion*limit.PromptTokenBound +
                limit.CompletionPerMillion*CompletionLimit)<=approval.MaximumMicros;
    }

    internal bool Allows(long ceiling, Variant[] products)
    {
        return approval.Region is "eu" or "us" && approval.RegionalProcessing && approval.ZdrOnly &&
            approval.StrictOutput && approval.ValidUntil > time.GetUtcNow().AddSeconds(60) &&
            approval.MaximumMicros > 0 && approval.MaximumMicros <= ceiling &&
            !string.IsNullOrWhiteSpace(approval.ProviderName) &&
            Key(approval.Model) && approval.Model.Count(c=>c=='/')==1 && !approval.Model.StartsWith("openrouter/",StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(token) && token.All(c=>char.IsAsciiLetterOrDigit(c) || c is '-' or '_') &&
            ReviewedRoute() && ReviewedPrice() &&
            products.Length is > 0 and <= 40 &&
            products.All(p => p.Form is "wireless-in-ear" or "in-ear" or "over-ear" or "on-ear");
    }

    private byte[] Payload(Variant[] products)
    {
        // No identity, user text, model name, URL, budget or source prose crosses this boundary.
        string options=JsonSerializer.Serialize(products.Select((p,i)=>new { slot=i, form=p.Form }));
        return JsonSerializer.SerializeToUtf8Bytes(new
        {
            model=approval.Model, stream=false, max_tokens=CompletionLimit,
            provider=new { only=new[] {approval.Endpoint}, allow_fallbacks=false, require_parameters=true,
                data_collection="deny", zdr=true, max_price=new { prompt=approval.Controls.PromptPerMillion,
                    completion=approval.Controls.CompletionPerMillion, request=0 } },
            messages=new[]
            {
                new { role="system",content="Select up to five options. Prefer distinct forms and preserve the given order within a form. Return only slot numbers." },
                new { role="user",content=options }
            },
            response_format=new
            {
                type="json_schema",
                json_schema=new
                {
                    name="shortlist", strict=true, schema=new
                    {
                        type="object", additionalProperties=false, required=new[] {"slots"},
                        properties=new { slots=new { type="array", minItems=1, maxItems=5,
                            items=new { type="integer",minimum=0,maximum=products.Length-1 } } }
                    }
                }
            }
        });
    }

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record Selection(int[] Slots);

    private static long? Cost(JsonElement response)
    {
        if (!response.TryGetProperty("usage",out var usage) || usage.ValueKind!=JsonValueKind.Object ||
            !usage.TryGetProperty("cost",out var cost) || cost.ValueKind!=JsonValueKind.Number ||
            !cost.TryGetDecimal(out var amount) || amount < 0 || amount > long.MaxValue / 1000000m)
            return null;
        return (long)decimal.Ceiling(amount * 1000000m);
    }

    public async Task<ProviderReply> Run(ResearchTask task, Variant[] variants, CancellationToken ct)
    {
        if (task.Intent.Preferences != null || !Allows(task.CeilingMicros, variants)) return new("Failed",0,null);
        using var request = new HttpRequestMessage(HttpMethod.Post,
            $"https://{approval.Region}.openrouter.ai/api/v1/chat/completions");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer",token);
        request.Content = new ByteArrayContent(Payload(variants));
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        using var response = await http.SendAsync(request,HttpCompletionOption.ResponseContentRead,ct);
        if (response.Content.Headers.ContentType?.MediaType!="application/json") return new("Interrupted",null,null);
        using var json=JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct),
            new JsonDocumentOptions { AllowDuplicateProperties=false, MaxDepth=16 });
        var root=json.RootElement;
        if (root.ValueKind!=JsonValueKind.Object) return new("Interrupted",null,null);
        long? spent=Cost(root);
        if (spent==null) return new("Interrupted",null,null);
        var rejected=new ProviderReply("Failed",spent,null);
        if (response.StatusCode!=HttpStatusCode.OK || spent>approval.MaximumMicros ||
            root.TryGetProperty("error",out _) || !root.TryGetProperty("provider",out var provider) ||
            provider.ValueKind!=JsonValueKind.String || provider.GetString()!=approval.ProviderName ||
            !root.TryGetProperty("model",out var model) || model.ValueKind!=JsonValueKind.String ||
            model.GetString()!=approval.Model || !root.TryGetProperty("choices",out var choices) ||
            choices.ValueKind!=JsonValueKind.Array || choices.GetArrayLength()!=1) return rejected;
        try
        {
            var item=choices[0];
            var message=item.GetProperty("message");
            if (item.GetProperty("finish_reason").GetString()!="stop" || message.GetProperty("role").GetString()!="assistant" ||
                message.TryGetProperty("tool_calls",out _) || message.TryGetProperty("function_call",out _) ||
                message.TryGetProperty("refusal",out var refusal) && refusal.ValueKind!=JsonValueKind.Null) return rejected;
            var content=message.GetProperty("content").GetString();
            if (content is not { Length: > 0 and <= 1024 }) return rejected;
            var slots=JsonSerializer.Deserialize<Selection>(content,ResearchJson.Options)?.Slots;
            if (slots is not { Length: > 0 and <= 5 } || slots.Any(i=>i<0 || i>=variants.Length) ||
                slots.Distinct().Count()!=slots.Length) return rejected;
            var picks=slots.Select(i=>variants[i]).ToArray();
            return new("Completed",spent,LocalResearch.Explain(task,picks));
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            return rejected;
        }
    }

    public void Dispose() => http.Dispose();
}
