using System.Diagnostics;
using System.Security.Cryptography;
using Catalog.Contracts;
using Npgsql;

namespace Catalog.Ingestion;

public static class PhotoPreview
{
    public const string Recipe = "soft-luma-v1";

    internal static bool CanProcess(int width, int height) =>
        width > 0 && height > 0 && Math.Max(width, height) <= 4096 && !PhotoLibrary.FullHd(width, height);

    internal static (int Width, int Height) Size(int width, int height)
    {
        var scale = Math.Min(2, Math.Max(1920d / Math.Max(width, height), 1080d / Math.Min(width, height)));
        scale = Math.Min(scale, 4096d / Math.Max(width, height));
        return ((int)Math.Round(width * scale), (int)Math.Round(height * scale));
    }

    public static Task<string> Prepare(string variant, string directory, string encoder, NpgsqlDataSource data,
        CancellationToken cancel, bool search = false) => Prepare(variant, directory, PhotoLibrary.Approvals(),
            editing => new PhotoImport.GrantLock(data, editing, search), (input, w, h, ct) => Render(encoder, input, w, h, ct), cancel);

    internal static async Task<string> Prepare(string variant, string directory, PhotoLibrary.Approval[] choices,
        Func<bool, IPhotoGrant> open, Func<ReadOnlyMemory<byte>, int, int, CancellationToken, Task<byte[]>> render,
        CancellationToken cancel)
    {
        var root = new DirectoryInfo(directory);
        if (!root.Exists || root.LinkTarget != null) return "invalid";
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        limit.CancelAfter(TimeSpan.FromSeconds(45));
        var token = limit.Token;
        foreach (var entry in choices.Where(e => e.Variant.Id == variant))
        {
            var key = ProductPhoto.Key(variant, entry.Sha256);
            var revision = entry.GrantVersion;
            await using (var access = open(false))
                if (!await access.Hold(key, revision, token)) continue;

            var original = new PhotoLibrary(directory, [entry]).Current.GetValueOrDefault(variant);
            if (original == null) continue;
            if (!CanProcess(entry.Width, entry.Height)) return "original";
            if (!entry.EditAllowed) return "denied";
            ReadOnlyMemory<byte> bytes;
            await using (var access = open(true))
            {
                if (!await access.Hold(key, revision, token)) return "denied";
                bytes = await original.ReadAsync(token);
                if (bytes.IsEmpty) return "invalid";
                if (!await access.Hold(key, revision, token)) return "denied";
            }

            // Rendering must not keep a grant lock or prevent withdrawal.
            var (w, h) = Size(entry.Width, entry.Height);
            var jpeg = await render(bytes, w, h, token);
            if (!JpegFrame.Matches(jpeg, w, h)) return "invalid";
            var digest = Convert.ToHexStringLower(SHA256.HashData(jpeg));
            if (digest == entry.Sha256) return "invalid";
            await using var edit = open(true);
            if (!await edit.Hold(key, revision, token)) return "denied";
            if ((await original.ReadAsync(token)).IsEmpty) return "invalid";
            var path = Path.Combine(directory, digest + ".jpg");
            if (Path.Exists(path)) return "conflict";
            var status = await PhotoImport.Install(root, jpeg, digest, edit, key, revision, token);
            return status == "stored"
                ? $"review original={entry.Sha256} sha256={digest} width={w} height={h} recipe={Recipe}"
                : status;
        }
        return "denied";
    }

    internal static async Task<byte[]> Render(string encoder, ReadOnlyMemory<byte> input, int width,
        int height, CancellationToken cancel)
    {
        var result = await RunEncoder(encoder, input, width, height, false, cancel);
        if (!JpegFrame.Matches(result, width, height)) throw new InvalidDataException("Unexpected JPEG dimensions.");
        await RunEncoder(encoder, result, width, height, true, cancel);
        return result;
    }

    private static async Task<byte[]> RunEncoder(string encoder, ReadOnlyMemory<byte> input, int width,
        int height, bool verify, CancellationToken cancel)
    {
        if (!Path.IsPathFullyQualified(encoder) || !File.Exists(encoder))
            throw new InvalidDataException("Set a trusted absolute encoder path.");
        var command = new ProcessStartInfo(encoder)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        var system = Environment.GetEnvironmentVariable("SystemRoot");
        command.Environment.Clear();
        if (system != null) command.Environment["SystemRoot"] = system;
        var filters = $"hqdn3d=0.8:0:0:0,scale={width}:{height}:flags=lanczos,setsar=1,eq=contrast=1.01,unsharp=3:3:0.25:3:3:0";
        foreach (var value in new[] { "-nostdin", "-v", "error", "-xerror", "-protocol_whitelist", "pipe",
            "-max_pixels", "16777216", "-threads", "1", "-filter_threads", "1", "-noautorotate",
            "-err_detect", "explode", "-f", "mjpeg", "-c:v", "mjpeg", "-i", "pipe:0", "-frames:v", "1", "-map_metadata", "-1" })
            command.ArgumentList.Add(value);
        string[] options = verify ? ["-f", "null", "pipe:1"] :
            ["-vf", filters, "-threads", "1", "-q:v", "2", "-pix_fmt", "yuvj444p", "-f", "mjpeg", "pipe:1"];
        foreach (var value in options)
            command.ArgumentList.Add(value);

        using var process = Process.Start(command) ?? throw new IOException("Encoder unavailable.");
        try
        {
            var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null, cancel);
            var output = new byte[verify ? 1 : PhotoLibrary.MaximumBytes + 1];
            var read = process.StandardOutput.BaseStream.ReadAtLeastAsync(output, output.Length, false, cancel);
            await process.StandardInput.BaseStream.WriteAsync(input, cancel);
            process.StandardInput.Close();
            var count = await read;
            if (count == output.Length) throw new InvalidDataException("Presentation too large.");
            await process.WaitForExitAsync(cancel);
            await errors;
            if (process.ExitCode != 0) throw new InvalidDataException("JPEG conversion failed.");
            return output[..count];
        }
        finally
        {
            if (!process.HasExited) process.Kill();
            await process.WaitForExitAsync();
        }
    }
}
