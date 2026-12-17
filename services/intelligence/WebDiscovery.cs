using System.Text.Json;
using System.Text.RegularExpressions;
using Catalog.Contracts;

namespace Catalog.Intelligence;

// This approval belongs to the search processor. Model routing alone grants no search rights.
internal sealed record SearchApproval(Variant Product, string Revision, string Topic, string Maker,
    string Other, string Region, bool RegionalPlan, bool ProcessingApproved, bool RetentionApproved,
    long SearchMicros, DateTimeOffset ExpiresAt);

internal sealed record SearchScope(string Id, string Topic, string Revision, string Maker, string Other,
    string Key, DateTimeOffset ExpiresAt)
{
    internal static bool Requested(ResearchTask task) =>
        task is { Operation: "research", Intent: { Deep: true, Preferences: null, VariantIds.Length: 1,
            Topics: ["weight" or "driver" or "enclosure" or "impedance" or "sensitivity"] } };

    internal bool Approved(SearchApproval grant, ResearchTask task, Variant product,
        string region, DateTimeOffset deadline)
    {
        static bool Host(string value) => value.Length <= 253 && Uri.CheckHostName(value)==UriHostNameType.Dns &&
            value.Contains('.') && value.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '.' or '-');
        static bool Label(string value) =>
            Regex.IsMatch(value, @"\A[A-Za-z0-9][A-Za-z0-9 .()+_-]{0,79}\z", RegexOptions.NonBacktracking);
        return Requested(task) && task.Intent.VariantIds[0]==Id && product.Id==Id && grant.Product==product &&
            Label(product.Brand) && Label(product.Model) && Revision==grant.Revision &&
            task.Intent.Topics[0]==Topic && Topic==grant.Topic && Maker==grant.Maker && Other==grant.Other &&
            Maker!=Other && Host(Maker) && Host(Other) && region==grant.Region &&
            grant.RegionalPlan && grant.ProcessingApproved && grant.RetentionApproved && grant.SearchMicros>0 &&
            deadline<grant.ExpiresAt && deadline<ExpiresAt;
    }

    internal object Plugin() => new
    {
        id="web", engine="exa", mode="auto", max_results=2, include_domains=new[] { Maker, Other }
    };

    // The review queue knows which documents were already closed for this source version.
    internal string[] References(JsonElement message)
    {
        if (!message.TryGetProperty("annotations",out var notes)) return [];
        if (notes.ValueKind!=JsonValueKind.Array || notes.GetArrayLength()>2) throw new JsonException();
        var links=new List<string>(2);
        foreach (var note in notes.EnumerateArray())
        {
            if (note.GetProperty("type").GetString()!="url_citation") throw new JsonException();
            var url=note.GetProperty("url_citation").GetProperty("url").GetString();
            if (url is not { Length: > 0 and <= 320 }) throw new JsonException();
            var match=Regex.Match(url,@"\Ahttps://([a-z0-9.-]+)/(manuals|support)/[1-9][0-9]{0,9}\z",
                RegexOptions.NonBacktracking);
            var host=match.Groups[1].Value;
            if (!match.Success || host!=Maker && host!=Other) throw new JsonException();
            if (!links.Contains(url)) links.Add(url);
        }
        return [..links];
    }
}
