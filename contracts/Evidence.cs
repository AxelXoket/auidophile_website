namespace Catalog.Contracts;

public sealed record SourceProof(string Source, string Url, long SourceVersion, long FieldVersion,
    string License, string Digest, DateTimeOffset ObservedAt, DateTimeOffset ExpiresAt);

public sealed record Sample(decimal Hz, decimal Value);

public sealed record Measurement(string Method, string MethodVersion, string Rig, string Calibration,
    string Software, string Fit, string Channel, string Baseline, decimal? Uncertainty, Sample[] Points)
{
    public bool Valid(string kind)
    {
        if (Points is not { Length: >= 2 and <= 4096 } || Uncertainty is < 0 or > 10000 ||
            Channel is not ("left" or "right" or "mean") ||
            !new[] { Method, MethodVersion, Rig, Calibration, Software, Fit, Baseline }.All(FieldValue.Text))
            return false;
        decimal last = 0;
        foreach (var point in Points)
        {
            if (point == null || point.Hz <= last || point.Hz > 200000 ||
                point.Value is < -300 or > 300 || kind == "distortion" && point.Value < 0) return false;
            last = point.Hz;
        }
        return true;
    }

    public string? Difference(Measurement other)
    {
        if (Method != other.Method || MethodVersion != other.MethodVersion) return "method";
        if (Rig != other.Rig) return "rig";
        if (Calibration != other.Calibration) return "calibration";
        if (Software != other.Software) return "software";
        if (Fit != other.Fit) return "fit";
        if (Channel != other.Channel) return "channel";
        return Baseline != other.Baseline ? "baseline" : null;
    }
}

public sealed record FieldValue(string Revision, string Kind, string Unit, decimal? Number = null,
    string? Label = null, Measurement? Curve = null)
{
    internal static bool Text(string? value) => value is { Length: > 0 and <= 96 } &&
        value.Trim() == value && !value.Any(char.IsControl);

    public bool Valid() => Text(Revision) && (Kind switch
    {
        "weight" => Scalar("g", 5000),
        "impedance" => Scalar("ohm", 100000),
        "sensitivity" => Unit is "dB/V" or "dB/mW" && Scalar(Unit, 300),
        "enclosure" => Tag() && Label is "open" or "closed" or "semi-open",
        "driver" => Tag() && Label is "planar" or "dynamic" or "armature" or "electrostatic" or "hybrid",
        "frequency-response" or "isolation" => Series("dB"),
        "distortion" => Series("%"),
        _ => false
    });

    private bool Scalar(string unit, decimal max) => Label == null && Curve == null &&
        Unit == unit && Number > 0 && Number <= max;
    private bool Tag() => Unit == "category" && Number == null && Curve == null;
    private bool Series(string unit) => Unit == unit && Number == null && Label == null && Curve?.Valid(Kind) == true;
}

public sealed record VerifiedField(Variant Variant, FieldValue Value, SourceProof[] Proofs, bool Searchable = false);
public sealed record FieldEvent(Variant Variant, long HardwareVersion, FieldValue Value, string Source,
    long SourceVersion, long FieldVersion, long Sequence, string Url, string Digest, DateTimeOffset ObservedAt);
public sealed record OpinionEvent(Variant Variant, long HardwareVersion, string Source, string Category,
    long SourceVersion, long FieldVersion, string Digest, string Url, string Topic, string Setting,
    string Position, DateTimeOffset ObservedAt);
public sealed record DeviceSetup(string Platform, string OsVersion, string Device, string Firmware,
    string Region, string App, string AppVersion, string Transport, string Setting);
public sealed record CompatibilityEvent(Variant Variant, long HardwareVersion, string Source,
    long SourceVersion, long FieldVersion, long Sequence, string Digest, string Url, DateTimeOffset ObservedAt,
    string Feature, DeviceSetup Setup, bool Supported);
public sealed record DeviceFinding(string Feature, DeviceSetup Setup, bool Supported, SourceProof[] Proofs);
public sealed record DeviceSupport(string VariantId, string Revision, bool Truncated, DeviceFinding[] Results);
public sealed record ComparisonLimit(string VariantId, string Reason);
public sealed record PublishedField(FieldValue Value, SourceProof[] Proofs, ComparisonLimit[] IncompatibleWith);
