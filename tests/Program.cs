using System.Diagnostics;

var elapsed = Stopwatch.StartNew();
await FeedChecks.Run();
await DiscoveryChecks.Run();
await PublicationChecks.Run();
await ApiChecks.Run();
await EvidenceChecks.Run();
await PhotoChecks.Run(args.Contains("--photos"));
await PhotoChoiceChecks.Run();
if (args is ["--photo-render", var encoder, var pattern, var result])
    await PhotoChoiceChecks.Render(encoder, pattern, result);
if (args.Contains("--photos"))
{
    await PhotoDeliveryChecks.Run();
    await PhotoImportChecks.Run();
}
Console.WriteLine($"failures={Check.Failed} elapsed={elapsed.ElapsedMilliseconds}ms");
return Check.Failed == 0 ? 0 : 1;

public static class Check
{
    public static void That(bool condition)
    {
        if (!condition) throw new InvalidOperationException("Assertion failed.");
    }

    public static async Task Case(string name, Func<Task> test)
    {
        try
        {
            await test();
            Console.WriteLine($"PASS {name}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"FAIL {name} {ex}");
            Failed++;
        }
    }

    public static int Failed { get; private set; }
}
