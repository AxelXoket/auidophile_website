using System.Diagnostics.Tracing;
using Catalog.Http;

namespace Catalog.Accounts;

[EventSource(Name = "Catalog-Access")]
internal sealed class AccessEvents : EventSource, IRequestEvents
{
    internal static readonly AccessEvents Log = new();
    private static readonly object Issued = new();

    private AccessEvents() { }

    [NonEvent]
    internal static void MarkSignIn(HttpContext context)
    {
        context.Items[Issued] = true;
    }

    [NonEvent]
    public void Observe(HttpContext context, string operation, int status, string state)
    {
        var outcome = state != "complete" ? state : (operation, status) switch
        {
            (_, 401 or 403) => "denied",
            (_, 429) => "limited",
            (_, >= 500) => "error",
            (_, 400 or 415 or 422) => "invalid",
            ("google", 302) => "redirect",
            ("register", 202) => "accepted",
            ("verify_email", 204) => "verified",
            ("password" or "google_callback", 202) => "factor_required",
            ("google_callback", 302) or ("password" or "factor", 204) =>
                context.Items.ContainsKey(Issued) ? "signed_in" : "unconfirmed",
            ("confirm", 200) => "enrolled",
            ("logout" or "logout_all", 204) => "signed_out",
            ("erase", 204) => "erased",
            _ => null
        };
        if (outcome != null) Access(status, operation, outcome);
    }

    [Event(1, Level = EventLevel.Informational)]
    private void Access(int status, string operation, string outcome) =>
        WriteEvent(1, status, operation, outcome);
}
