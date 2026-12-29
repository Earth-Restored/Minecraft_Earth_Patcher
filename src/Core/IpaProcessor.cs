using Serilog;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace MCEPatcher.Core;

public static class IpaProcessor
{
    public static readonly string IpaHash = "91E235E52D430123FB73479512AD8BBE238518729BE9C6A0F372B9AFC876573B";

    internal static bool Autonomous { get; private set; }

    public static bool VerifyHash(Stream stream)
    {
        byte[] hashBytes = SHA256.HashData(stream);
        var hash = Convert.ToHexString(hashBytes);
        return hash == IpaHash;
    }

    public static async Task<bool> Run(Options options)
    {
        string inputIpa = options.InIpa;
        string outputIpa = options.OutIpa;

        if (!File.Exists(inputIpa))
        {
            Log.Fatal($"In ipa '{inputIpa}' doesn't exist");
            return false;
        }

        if (string.Equals(Path.GetFullPath(inputIpa), Path.GetFullPath(outputIpa), StringComparison.OrdinalIgnoreCase))
        {
            Log.Fatal("Input and output IPA paths must be different");
            return false;
        }

        await using var inputStream = new FileStream(inputIpa, FileMode.Open, FileAccess.Read, FileShare.Read);
        await using var outputStream = new FileStream(outputIpa, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        return await RunAsync(inputStream, outputStream, options);
    }

    public static async Task<bool> RunAsync(Stream inIpaStream, Stream outIpaStream, Options options, CancellationToken cancellationToken = default)
    {
        Autonomous = options.Autonomous;

        var locatorProtocol = options.LocatorProtocol is 0 ? "http://" : "https://";
        var locatorBaseUrl = $"{locatorProtocol}{options.LocatorHostname}";

        PatchProgress.BeginStep("Extracting IPA binaries");
        await YieldIfBrowserAsync(cancellationToken);

        using var inZip = new ZipArchive(inIpaStream, ZipArchiveMode.Read, leaveOpen: true);

        string? appEntryPrefix = null;
        foreach (var entry in inZip.Entries)
        {
            if (entry.FullName.StartsWith("Payload/", StringComparison.OrdinalIgnoreCase))
            {
                var rest = entry.FullName.AsSpan("Payload/".Length);
                var slash = rest.IndexOf('/');
                if (slash > 0 && rest[..slash].EndsWith(".app", StringComparison.OrdinalIgnoreCase))
                {
                    appEntryPrefix = $"Payload/{rest[..slash]}/";
                    break;
                }
            }
        }

        if (appEntryPrefix is null)
        {
            Log.Fatal("No .app bundle found in Payload");
            return false;
        }

        var exeEntryName = $"{appEntryPrefix}minecraftearthtf";
        var xalEntryName = $"{appEntryPrefix}Frameworks/Xal.framework/Xal";
        var plistEntryName = $"{appEntryPrefix}Info.plist";

        var exeEntry = FindEntry(inZip, exeEntryName);
        if (exeEntry is null)
        {
            Log.Fatal($"Main executable not found at '{exeEntryName}'");
            return false;
        }

        var exeData = await ReadEntryBytesAsync(exeEntry, progress => PatchProgress.ReportProgress(progress * 0.90), cancellationToken);

        var xalEntry = FindEntry(inZip, xalEntryName);
        byte[]? xalData = null;
        if (options.ChangeXalAuthAddress || options.ForceInAppWebView)
        {
            if (xalEntry is null)
            {
                Log.Fatal($"Xal framework not found at '{xalEntryName}'");
                return false;
            }

            xalData = await ReadEntryBytesAsync(xalEntry, progress => PatchProgress.ReportProgress(0.90 + progress * 0.08), cancellationToken);
        }

        var plistEntry = FindEntry(inZip, plistEntryName);
        var plistText = plistEntry is not null ? Encoding.UTF8.GetString(await ReadEntryBytesAsync(plistEntry, null, cancellationToken)) : null;
        PatchProgress.ReportProgress(1.0);

        Log.Debug("Done");

        PatchProgress.BeginStep("Applying patches");
        await YieldIfBrowserAsync(cancellationToken);

        if (options.ChangeLocatorAddress)
        {
            Log.Information("Patching locator address");
            var searchBytes = Encoding.ASCII.GetBytes("https://locator.mceserv.net");
            var replaceBytes = AsciiToFixedBytes(locatorBaseUrl, 27);
            GlobalReplaceBytes(exeData, searchBytes, replaceBytes);
            Log.Debug("Done");
            PatchProgress.ReportProgress(0.15);
            await YieldIfBrowserAsync(cancellationToken);
        }

        if (options.DisableSunsetTimeCheck)
        {
            Log.Information("Disabling sunset time check");
            byte[] sunsetPatch = [0xE1, 0x05, 0x00, 0x54];
            Array.Copy(sunsetPatch, 0, exeData, 0x1129080, sunsetPatch.Length);
            Log.Debug("Done");
        }

        Log.Information("Removing sunset notice and persisting safety confirmation");
        PatchSunsetNoticeAndSafetyWarning(exeData);
        Log.Debug("Done");

        if (options.DisableSpeedLimit)
        {
            Log.Information("Disabling moving-too-fast speed limit");
            PatchSpeedLimit(exeData);
            Log.Debug("Done");
            PatchProgress.ReportProgress(0.30);
            await YieldIfBrowserAsync(cancellationToken);
        }

        Log.Information("Aligning symbol string table");
        AlignSymbolStringTable(exeData);
        Log.Debug("Done");
        PatchProgress.ReportProgress(0.45);
        await YieldIfBrowserAsync(cancellationToken);

        if (options.ChangeAppName && !string.IsNullOrWhiteSpace(options.AppName) && plistText is not null)
        {
            Log.Information($"Changing app name to '{options.AppName}'");
            plistText = PatchAppNameText(plistText, options.AppName);
            Log.Debug("Done");
        }

        if (options.ChangeXalAuthAddress && xalData is not null)
        {
            var xalScheme = options.XalProtocol.HasValue
                ? (options.XalProtocol.Value is 0 ? "http" : "https")
                : (options.Protocol is 0 ? "http" : "https");
            var xalHostname = string.IsNullOrWhiteSpace(options.XalHostname)
                ? options.Hostname.Trim().ToLowerInvariant()
                : options.XalHostname.Trim().ToLowerInvariant();

            Log.Information("Patching Xal auth address");
            PatchXalAuth(xalData, xalScheme, xalHostname);
            Log.Debug("Done");
        }

        if (options.ForceInAppWebView && xalData is not null)
        {
            Log.Information("Patching Xal web auth presentation");
            PatchXalWebViewPresentation(xalData);
            Log.Debug("Done");
        }

        if (plistText is not null)
        {
            Log.Information("Patching ATS exceptions for redirected endpoints");
            plistText = PatchInfoPlistAtsText(plistText,
                options.Hostname?.Trim()?.ToLowerInvariant(),
                options.LocatorHostname?.Trim()?.ToLowerInvariant(),
                options.XalHostname?.Trim()?.ToLowerInvariant(),
                options.PlayfabApiHostname?.Trim()?.ToLowerInvariant(),
                options.XboxABHostname?.Trim()?.ToLowerInvariant(),
                options.XboxLiveHostname?.Trim()?.ToLowerInvariant());
            Log.Debug("Done");
        }

        if (options.ChangePlayfabApiAddress || options.ChangeXboxABAddress || options.ChangeXboxLiveAddress)
        {
            Log.Information("Patching service endpoints");
            PatchServiceEndpoints(exeData,
                options.Protocol == 0 ? "http" : "https",
                options.Hostname?.Trim()?.ToLowerInvariant() ?? "",
                options.ChangeXboxLiveAddress,
                options.ChangeXboxABAddress,
                options.ChangePlayfabApiAddress,
                options.XboxLiveProtocol.HasValue ? (options.XboxLiveProtocol.Value is 0 ? "http" : "https") : null,
                options.XboxLiveHostname,
                options.XboxABProtocol.HasValue ? (options.XboxABProtocol.Value is 0 ? "http" : "https") : null,
                options.XboxABHostname,
                options.PlayfabApiProtocol.HasValue ? (options.PlayfabApiProtocol.Value is 0 ? "http" : "https") : null,
                options.PlayfabApiHostname);
            Log.Debug("Done");
            PatchProgress.ReportProgress(0.75);
            await YieldIfBrowserAsync(cancellationToken);
        }

        if (options.ChangeSkinPackKey)
        {
            Log.Information("Patching skin pack encryption key");
            PatchSkinPackKey(exeData, options.SkinPackKey);
            Log.Debug("Done");
            PatchProgress.ReportProgress(0.90);
            await YieldIfBrowserAsync(cancellationToken);
        }

        if (options.ForceInteractiveSignIn)
        {
            Log.Information("Forcing interactive sign-in");
            PatchForceInteractiveSignIn(exeData);
            Log.Debug("Done");
        }

        PatchProgress.ReportProgress(1.0);
        PatchProgress.BeginStep("Building IPA");
        await YieldIfBrowserAsync(cancellationToken);

        var patchedBuffers = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
        {
            [exeEntryName] = exeData,
        };

        if (xalData is not null)
        {
            patchedBuffers[xalEntryName] = xalData;
        }

        if (plistText is not null)
        {
            patchedBuffers[plistEntryName] = new UTF8Encoding(false).GetBytes(plistText);
        }

        // dispose ZipArchive reader and use RawZipRebuilder so untouched entries are raw-copied while only the 3 patched files are re-compressed, preserving ExternalAttributes
        inZip.Dispose();

        var rawEntries = RawZipRebuilder.ReadCentralDirectory(inIpaStream);
        var writer = new RawZipRebuilder.Writer(outIpaStream);
        var compressLevel = OperatingSystem.IsBrowser() ? CompressionLevel.Fastest : CompressionLevel.Optimal;

        var totalWeight = 0L;
        foreach (var entry in rawEntries)
        {
            if (options.RemoveDrm
                && entry.Name.StartsWith(appEntryPrefix, StringComparison.OrdinalIgnoreCase)
                && (IsDirectChildEntry(entry.Name, appEntryPrefix, "_CodeSignature")
                    || IsDirectChildEntry(entry.Name, appEntryPrefix, "SC_Info")
                    || IsDirectChildEntry(entry.Name, appEntryPrefix, "Zachary@Cracks")))
            {
                continue;
            }

            totalWeight += patchedBuffers.TryGetValue(entry.Name, out var patchedBuffer) ? patchedBuffer.Length * 4L : entry.CompressedSize;
        }

        if (totalWeight <= 0)
        {
            totalWeight = 1;
        }

        var doneWeight = 0L;
        var lastReported = -1d;

        void ReportBytes(long bytes, int multiplier)
        {
            doneWeight += bytes * multiplier;
            var frac = double.Min(1.0, (double)doneWeight / totalWeight);

            if (frac - lastReported >= 0.005)
            {
                lastReported = frac;
                PatchProgress.ReportProgress(frac);
            }
        }

        var processed = 0;
        foreach (var entry in rawEntries)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (options.RemoveDrm
                && entry.Name.StartsWith(appEntryPrefix, StringComparison.OrdinalIgnoreCase)
                && (IsDirectChildEntry(entry.Name, appEntryPrefix, "_CodeSignature")
                    || IsDirectChildEntry(entry.Name, appEntryPrefix, "SC_Info")
                    || IsDirectChildEntry(entry.Name, appEntryPrefix, "Zachary@Cracks")))
            {
                continue;
            }

            if (patchedBuffers.TryGetValue(entry.Name, out var buffer))
            {
                await writer.WriteBytesEntryAsync(entry.Name, buffer, store: false, compressLevel, alignStored: 1, externalAttributes: entry.ExternalAttributes, onBytesProcessed: bytes => ReportBytes(bytes, 4), cancellationToken: cancellationToken);
            }
            else
            {
                await writer.CopyRawEntryAsync(inIpaStream, entry, alignStored: 1, onBytesProcessed: bytes => ReportBytes(bytes, 1), cancellationToken: cancellationToken);
            }

            processed++;
            if (OperatingSystem.IsBrowser() && processed % 200 is 0)
            {
                await Task.Delay(1, cancellationToken);
            }
        }

        writer.Finish();
        PatchProgress.ReportProgress(1.0);

        Log.Warning("The patched IPA is not signed. Sign it with the keychain access groups <TEAMID>.com.microsoft.xal and " + "<TEAMID>.com.microsoft.adalcache in its entitlements, or Xbox sign-in fails before it sends any request. See the README for details.");

        Log.Information("Finished");
        return true;
    }

    private static ZipArchiveEntry? FindEntry(ZipArchive zip, string fullName)
        => zip.Entries.FirstOrDefault(e => string.Equals(e.FullName, fullName, StringComparison.OrdinalIgnoreCase));

    private static Task YieldIfBrowserAsync(CancellationToken cancellationToken)
        => OperatingSystem.IsBrowser() ? Task.Delay(1, cancellationToken) : Task.CompletedTask;

    private static async Task<byte[]> ReadEntryBytesAsync(ZipArchiveEntry entry, Action<double>? onProgress, CancellationToken cancellationToken)
    {
        var total = entry.Length;
        using var stream = new MemoryStream(total > 0 && total <= int.MaxValue ? (int)total : 0);
        await using var entryStream = entry.Open();

        var buffer = new byte[512 * 1024];
        var readTotal = 0L;
        var sinceYield = 0L;
        int read;
        while ((read = await entryStream.ReadAsync(buffer, cancellationToken)) > 0)
        {
            stream.Write(buffer, 0, read);
            readTotal += read;
            sinceYield += read;
            if (total > 0)
            {
                onProgress?.Invoke(double.Min(1.0, (double)readTotal / total));
            }

            if (OperatingSystem.IsBrowser() && sinceYield >= 2 * 1024 * 1024)
            {
                sinceYield = 0;
                await Task.Delay(1, cancellationToken);
            }
        }

        onProgress?.Invoke(1.0);
        return stream.ToArray();
    }

    private static byte[] AsciiToFixedBytes(string input, int maxLen)
    {
        var bytes = Encoding.ASCII.GetBytes(input);
        if (bytes.Length > maxLen)
        {
            Array.Resize(ref bytes, maxLen);
        }
        else if (bytes.Length < maxLen)
        {
            Array.Resize(ref bytes, maxLen);
        }

        return bytes;
    }

    private static readonly (long Site, int Rd, long Slot)[] XalAdrRedirects =
    [
        (0xB1C58, 1, 0x1000),
        (0xB2D8C, 0, 0x1080),
        (0xB1C74, 1, 0x1100),
        (0x98CF0, 1, 0x1100),
        (0xB2628, 0, 0x1180),
        (0xB26F8, 0, 0x1180),
        (0x98CD8, 1, 0x1200),
    ];

    private static readonly byte[][] XalOriginalSites =
    [
        [0x01, 0xE1, 0x13, 0x70],
        [0xE0, 0x61, 0x13, 0x10],
        [0x01, 0xE1, 0x13, 0x10],
        [0x21, 0x30, 0x1F, 0x30],
        [0xC0, 0x9D, 0x13, 0x30],
        [0x40, 0x97, 0x13, 0x30],
        [0x61, 0x30, 0x1F, 0x50],
    ];

    private const long XalSchemeAddress = 0xD99BF;

    private static readonly (long Site, byte[] Original, byte[] Patched)[] XalWebViewDispatchSites =
    [
        (0x2B2D0, new byte[] { 0x0F, 0x00, 0x00, 0x14 }, new byte[] { 0x02, 0x00, 0x00, 0x14 }),
        (0x2B2D4, new byte[] { 0xA8, 0x01, 0x00, 0x34 }, new byte[] { 0x1F, 0x20, 0x03, 0xD5 }),
        (0x2B5E0, new byte[] { 0x48, 0x02, 0x00, 0x54 }, new byte[] { 0x4E, 0x02, 0x00, 0x54 }),
    ];

    private const long SunsetNoticeFunctionAddress = 0x161BE8C;

    private static readonly byte[] SunsetNoticeOriginalPrologue =
    [
        0xFF, 0xC3, 0x00, 0xD1, 0xF4, 0x4F, 0x01, 0xA9, 0xFD, 0x7B, 0x02, 0xA9, 0xFD, 0x83, 0x00, 0x91,
    ];

    // Replaces GpsModel::shouldShowSunsetModal to mark the sunset modal dismissed (model+0x300 = 1) and return 0,
    // and places two helpers in the freed body:
    //   +0x10: checks persisted BoolOption vr_tap_turn (0x110) before showing gps_trespassing_modal ("Be nice!...")
    //   +0x34: sets vr_tap_turn = true and flushes Options::save() when the player taps OK, then tail-calls original
    private static readonly byte[] SunsetNoticeAndSafetyWarningStub =
    [
        0x28, 0x00, 0x80, 0x52, 0x08, 0x00, 0x0C, 0x39, 0xE0, 0x03, 0x1F, 0x2A, 0xC0, 0x03, 0x5F, 0xD6,
        0xE0, 0x03, 0x13, 0xAA, 0xB0, 0x08, 0x00, 0x94, 0x80, 0x0B, 0x00, 0xB4, 0x01, 0x22, 0x80, 0x52,
        0x89, 0xD0, 0xCA, 0x97, 0x20, 0x0B, 0x00, 0xB4, 0x9F, 0x26, 0x51, 0x94, 0xA0, 0x07, 0x00, 0x37,
        0x56, 0x00, 0x00, 0x14, 0xF3, 0x53, 0xBE, 0xA9, 0xFD, 0x7B, 0x01, 0xA9, 0xF3, 0x03, 0x00, 0xAA,
        0xA5, 0x08, 0x00, 0x94, 0x40, 0x01, 0x00, 0xB4, 0xF4, 0x03, 0x00, 0xAA, 0x01, 0x22, 0x80, 0x52,
        0x7D, 0xD0, 0xCA, 0x97, 0xC0, 0x00, 0x00, 0xB4, 0x21, 0x00, 0x80, 0x52, 0x22, 0x00, 0x80, 0x52,
        0x7F, 0x35, 0x51, 0x94, 0xE0, 0x03, 0x14, 0xAA, 0x57, 0x31, 0xCB, 0x97, 0xE0, 0x03, 0x13, 0xAA,
        0xFD, 0x7B, 0x41, 0xA9, 0xF3, 0x53, 0xC2, 0xA8, 0x9C, 0x01, 0x00, 0x14,
    ];

    private const long SafetyWarningCheckSiteAddress = 0x161BFA8;
    private static readonly byte[] SafetyWarningCheckSiteOriginal = [0x60, 0x03, 0x00, 0x34];
    private static readonly byte[] SafetyWarningCheckSitePatched = [0xA0, 0xF7, 0xFF, 0x34];

    private const long SafetyWarningAcceptSiteAddress = 0x159164C;
    private static readonly byte[] SafetyWarningAcceptSiteOriginal = [0xCA, 0x2B, 0x02, 0x94];
    private static readonly byte[] SafetyWarningAcceptSitePatched = [0x1D, 0x2A, 0x02, 0x94];

    private static void PatchSunsetNoticeAndSafetyWarning(byte[] data)
    {
        var actualPrologue = new byte[SunsetNoticeOriginalPrologue.Length];
        Array.Copy(data, SunsetNoticeFunctionAddress, actualPrologue, 0, actualPrologue.Length);
        if (!actualPrologue.SequenceEqual(SunsetNoticeOriginalPrologue))
        {
            throw new InvalidDataException($"Unexpected bytes at sunset modal function 0x{SunsetNoticeFunctionAddress:X} (found {Convert.ToHexString(actualPrologue)}, expected {Convert.ToHexString(SunsetNoticeOriginalPrologue)}), the binary may be different from the supported version");
        }

        var actualCheck = new byte[4];
        Array.Copy(data, SafetyWarningCheckSiteAddress, actualCheck, 0, 4);
        if (!actualCheck.SequenceEqual(SafetyWarningCheckSiteOriginal))
        {
            throw new InvalidDataException($"Unexpected bytes at safety warning check site 0x{SafetyWarningCheckSiteAddress:X} (found {Convert.ToHexString(actualCheck)}, expected {Convert.ToHexString(SafetyWarningCheckSiteOriginal)}), the binary may be different from the supported version");
        }

        var actualAccept = new byte[4];
        Array.Copy(data, SafetyWarningAcceptSiteAddress, actualAccept, 0, 4);
        if (!actualAccept.SequenceEqual(SafetyWarningAcceptSiteOriginal))
        {
            throw new InvalidDataException($"Unexpected bytes at safety warning accept site 0x{SafetyWarningAcceptSiteAddress:X} (found {Convert.ToHexString(actualAccept)}, expected {Convert.ToHexString(SafetyWarningAcceptSiteOriginal)}), the binary may be different from the supported version");
        }

        Array.Copy(SunsetNoticeAndSafetyWarningStub, 0, data, SunsetNoticeFunctionAddress, SunsetNoticeAndSafetyWarningStub.Length);
        Array.Copy(SafetyWarningCheckSitePatched, 0, data, SafetyWarningCheckSiteAddress, 4);
        Array.Copy(SafetyWarningAcceptSitePatched, 0, data, SafetyWarningAcceptSiteAddress, 4);
    }

    private const long ForceInteractiveSignInAddress = 0x6F9314;

    private static readonly byte[] ForceInteractiveSignInOriginal = [0x62, 0x02, 0x00, 0x34];
    private static readonly byte[] ForceInteractiveSignInPatched = [0x1F, 0x20, 0x03, 0xD5];

    private const long SpeedLimitGateAddress = 0x1869BD4;

    private static readonly byte[] SpeedLimitGateOriginal = [0xCB, 0x06, 0x00, 0x54];
    private static readonly byte[] SpeedLimitGatePatched = [0x36, 0x00, 0x00, 0x14];

    private const long SkinPackKeyFunctionAddress = 0x961C04;

    private static readonly byte[] SkinPackKeyOriginalPrologue =
    [
        0xFC, 0x6F, 0xBA, 0xA9, 0xFA, 0x67, 0x01, 0xA9, 0xF8, 0x5F, 0x02, 0xA9, 0xF6, 0x57, 0x03, 0xA9,
    ];

    private static readonly byte[] SkinPackKeyStub =
    [
        0xFD, 0x7B, 0xBE, 0xA9, 0xF3, 0x0B, 0x00, 0xF9, 0xF3, 0x03, 0x08, 0xAA, 0x00, 0x06, 0x80, 0x52,
        0xE9, 0x4B, 0xD2, 0x94, 0xC9, 0x01, 0x00, 0x10, 0x20, 0x05, 0x40, 0xAD, 0x00, 0x04, 0x00, 0xAD,
        0x1F, 0x80, 0x00, 0x39, 0x08, 0x06, 0x80, 0xD2, 0x08, 0x01, 0x41, 0xB2, 0x09, 0x04, 0x80, 0x52,
        0x60, 0x02, 0x00, 0xF9, 0x69, 0xA2, 0x00, 0xA9, 0xF3, 0x0B, 0x40, 0xF9, 0xFD, 0x7B, 0xC2, 0xA8,
        0xC0, 0x03, 0x5F, 0xD6, 0x1F, 0x20, 0x03, 0xD5, 0x1F, 0x20, 0x03, 0xD5,
    ];

    private static void PatchSkinPackKey(byte[] data, string skinPackKey)
    {
        if (!Patcher.IsValidSkinPackKey(skinPackKey))
        {
            throw new InvalidDataException($"Skin pack encryption key must be exactly {Patcher.SkinPackKeyLength} non-null ASCII characters.");
        }

        var actual = new byte[SkinPackKeyOriginalPrologue.Length];
        Array.Copy(data, SkinPackKeyFunctionAddress, actual, 0, actual.Length);
        if (!actual.SequenceEqual(SkinPackKeyOriginalPrologue))
        {
            throw new InvalidDataException($"Unexpected bytes at skin pack key function 0x{SkinPackKeyFunctionAddress:X} (found {Convert.ToHexString(actual)}, expected {Convert.ToHexString(SkinPackKeyOriginalPrologue)}), the binary may be different from the supported version");
        }

        var keyBytes = Encoding.ASCII.GetBytes(skinPackKey);
        Array.Copy(SkinPackKeyStub, 0, data, SkinPackKeyFunctionAddress, SkinPackKeyStub.Length);
        Array.Copy(keyBytes, 0, data, SkinPackKeyFunctionAddress + SkinPackKeyStub.Length, keyBytes.Length);
    }

    private static void PatchSpeedLimit(byte[] data)
    {
        var actual = new byte[4];
        Array.Copy(data, SpeedLimitGateAddress, actual, 0, 4);
        if (!actual.SequenceEqual(SpeedLimitGateOriginal))
        {
            throw new InvalidDataException($"Unexpected bytes at speed limit gate 0x{SpeedLimitGateAddress:X} (found {Convert.ToHexString(actual)}, expected {Convert.ToHexString(SpeedLimitGateOriginal)}), the binary may be different from the supported version");
        }

        Array.Copy(SpeedLimitGatePatched, 0, data, SpeedLimitGateAddress, 4);
    }

    private static void PatchForceInteractiveSignIn(byte[] data)
    {
        var actual = new byte[4];
        Array.Copy(data, ForceInteractiveSignInAddress, actual, 0, 4);
        if (!actual.SequenceEqual(ForceInteractiveSignInOriginal))
        {
            throw new InvalidDataException($"Unexpected bytes at interactive sign-in dispatch site 0x{ForceInteractiveSignInAddress:X} (found {Convert.ToHexString(actual)}, expected {Convert.ToHexString(ForceInteractiveSignInOriginal)}), the binary may be different from the supported version");
        }

        Array.Copy(ForceInteractiveSignInPatched, 0, data, ForceInteractiveSignInAddress, 4);
    }

    private const uint LcSymtab = 0x2;

    // iOS 27 refuses to dlopen a binary whose string table isn't 8-byte aligned, which breaks LiveContainer
    private static void AlignSymbolStringTable(byte[] data)
    {
        var ncmds = BitConverter.ToInt32(data, 16);
        var cmdOffset = 32;

        for (var i = 0; i < ncmds; i++)
        {
            var cmd = BitConverter.ToUInt32(data, cmdOffset);
            if (cmd == LcSymtab)
            {
                var strOff = BitConverter.ToInt32(data, cmdOffset + 16);
                var strSize = BitConverter.ToInt32(data, cmdOffset + 20);
                var pad = -strOff & 7;
                if (pad is 0)
                {
                    return;
                }

                if (data.AsSpan(strOff + strSize, pad).ContainsAnyExcept((byte)0))
                {
                    throw new InvalidDataException("No free space after the symbol string table, the binary may be different from the supported version");
                }

                Array.Copy(data, strOff, data, strOff + pad, strSize);
                Array.Clear(data, strOff, pad);
                BitConverter.TryWriteBytes(data.AsSpan(cmdOffset + 16), strOff + pad);
                return;
            }

            cmdOffset += BitConverter.ToInt32(data, cmdOffset + 4);
        }

        throw new InvalidDataException("LC_SYMTAB not found in the main executable");
    }

    private static void PatchXalWebViewPresentation(byte[] data)
    {
        foreach (var (site, original, patched) in XalWebViewDispatchSites)
        {
            var actual = new byte[4];
            Array.Copy(data, site, actual, 0, 4);

            if (!actual.SequenceEqual(original))
            {
                throw new InvalidDataException($"Unexpected bytes at Xal web view dispatch site 0x{site:X} (found {Convert.ToHexString(actual)}, expected {Convert.ToHexString(original)}), the binary may be different from the supported version");
            }

            Array.Copy(patched, 0, data, site, 4);
        }
    }

    private static void PatchXalAuth(byte[] data, string scheme, string hostname)
    {
        for (var i = 0; i < XalAdrRedirects.Length; i++)
        {
            var site = XalAdrRedirects[i].Site;
            var actual = new byte[4];
            Array.Copy(data, site, actual, 0, 4);

            if (!actual.SequenceEqual(XalOriginalSites[i]))
            {
                throw new InvalidDataException($"Unexpected bytes at Xal ADR site 0x{site:X}, the binary may be different from the supported version");
            }
        }

        string[] slots =
        [
            $"{scheme}://{hostname}/auth.xboxlive.com",
            $"%s{hostname}/%s%s.xboxlive.com",
            $"{scheme}://{hostname}/xboxlive.com",
            $"{scheme}://{hostname}/%s.live%s.com",
            $"*.{hostname}",
        ];

        for (var i = 0; i < slots.Length; i++)
        {
            var bytes = Encoding.ASCII.GetBytes(slots[i] + "\0");
            if (bytes.Length > 0x80)
            {
                throw new InvalidDataException($"Xal redirect string is too long for slot 0x{0x1000 + i * 0x80:X}");
            }

            Array.Copy(bytes, 0, data, 0x1000 + i * 0x80, bytes.Length);
        }

        foreach (var (site, rd, slot) in XalAdrRedirects)
        {
            Array.Copy(EncodeAdr(site, rd, slot), 0, data, site, 4);
        }

        if (scheme is "http")
        {
            data[XalSchemeAddress + 4] = 0x3A; // 's' -> ':'
            data[XalSchemeAddress + 5] = 0x2F; // ':' -> '/'
            data[XalSchemeAddress + 7] = 0x00; // '/' -> NUL
        }
    }

    private static string PatchInfoPlistAtsText(string text, params ReadOnlySpan<string?> hostnames)
    {
        var hosts = new List<string>();
        foreach (var hostname in hostnames)
        {
            if (!string.IsNullOrWhiteSpace(hostname) && !hosts.Contains(hostname))
            {
                hosts.Add(hostname);
            }
        }

        var hostEntries = string.Join("", hosts.Select(host =>
            $"            <key>{EscapeXml(StripPort(host))}</key>\n" +
            "            <dict>\n" +
            "                <key>NSExceptionAllowsInsecureHTTPLoads</key>\n" +
            "                <true/>\n" +
            "                <key>NSIncludesSubdomains</key>\n" +
            "                <true/>\n" +
            "            </dict>\n"));

        var boolKeys =
            "        <key>NSAllowsArbitraryLoads</key>\n" +
            "        <true/>\n" +
            "        <key>NSAllowsLocalNetworking</key>\n" +
            "        <true/>\n" +
            "        <key>NSAllowsArbitraryLoadsInWebContent</key>\n" +
            "        <true/>\n";

        const string atsKey = "<key>NSAppTransportSecurity</key>";
        int atsKeyIdx = text.IndexOf(atsKey, StringComparison.Ordinal);

        if (atsKeyIdx >= 0)
        {
            var open = text.IndexOf("<dict>", atsKeyIdx, StringComparison.Ordinal);
            var close = FindDictClose(text, open);
            if (open < 0 || close < 0)
            {
                return text;
            }

            text = text.Insert(open + "<dict>".Length, "\n" + boolKeys);

            var newOpen = text.IndexOf("<dict>", text.IndexOf(atsKey, StringComparison.Ordinal), StringComparison.Ordinal);
            var newClose = FindDictClose(text, newOpen);
            var exKeyIdx = text.IndexOf("<key>NSExceptionDomains</key>", newOpen, StringComparison.Ordinal);

            if (exKeyIdx >= 0 && exKeyIdx < newClose)
            {
                var exOpen = text.IndexOf("<dict>", exKeyIdx, StringComparison.Ordinal);
                var exClose = FindDictClose(text, exOpen);
                if (exOpen < 0 || exClose < 0)
                {
                    return text;
                }

                text = text.Insert(exClose, hostEntries);
            }
            else
            {
                var exBlock =
                    "        <key>NSExceptionDomains</key>\n" +
                    "        <dict>\n" + hostEntries +
                    "        </dict>\n";
                text = text.Insert(newClose, exBlock);
            }
        }
        else
        {
            var atsBlock =
                "    <key>NSAppTransportSecurity</key>\n" +
                "    <dict>\n" + boolKeys +
                "        <key>NSExceptionDomains</key>\n" +
                "        <dict>\n" + hostEntries +
                "        </dict>\n" +
                "    </dict>\n";
            var plistClose = text.IndexOf("</plist>", StringComparison.Ordinal);
            if (plistClose < 0)
            {
                return text;
            }

            text = text.Insert(plistClose, atsBlock);
        }

        return text;
    }

    private static string EscapeXml(string value)
        => value.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");

    private static string StripPort(string host)
    {
        var colon = host.IndexOf(':');
        return colon > 0 ? host.Substring(0, colon) : host;
    }

    private static int FindDictClose(string text, int openIndex)
    {
        var depth = 0;
        var i = openIndex;
        while (i < text.Length)
        {
            if (text.IndexOf("<dict>", i, StringComparison.Ordinal) == i)
            {
                depth++;
                i += "<dict>".Length;
                continue;
            }
            if (text.IndexOf("</dict>", i, StringComparison.Ordinal) == i)
            {
                depth--;
                if (depth == 0)
                    return i;
                i += "</dict>".Length;
                continue;
            }

            i++;
        }

        return -1;
    }

    private static byte[] EncodeAdr(long pc, int rd, long target)
    {
        var imm = target - pc;
        if (imm < -0x100000 || imm > 0xFFFFF)
        {
            throw new InvalidDataException($"ADR out of range: 0x{pc:X} -> 0x{target:X}");
        }

        var immlo = imm & 3;
        var immhi = (imm >> 2) & 0x7FFFF;
        var insn = (uint)(((immhi << 5) | 0x10000000) | (immlo << 29) | (uint)rd);
        return BitConverter.GetBytes(insn);
    }

    private const long MainSlotAreaOffset = 0x43F75E0;
    private const long MainSlotAreaSize = 0x43F8000 - 0x43F75E0;
    private const long RealmsApiGateAddress = 0x57464;
    private const long UserAuthRealmsApiGateAddress = 0x2F0D0;
    private const long MultiplayerAuthInitAddress = 0x854F20;
    private const long MultiplayerAuthInitEndAddress = 0x854F94;
    private const long StdStringAssignCStrStubVm = 0x103DF4534L;
    private const long WebTokenRootKeyCheckAddress = 0x26A7454;

    private static readonly byte[] RealmsApiGateOriginal = [0x20, 0x07, 0x00, 0x34];
    private static readonly byte[] UserAuthRealmsApiGateOriginal = [0xC0, 0x00, 0x00, 0x34];
    private static readonly byte[] MultiplayerAuthInitOriginal = [0xE0, 0x07, 0x1C, 0x32, 0x25, 0x7F, 0xD6, 0x94];
    private static readonly byte[] WebTokenRootKeyCheckOriginal = [0xC0, 0x02, 0x00, 0x54];
    private static readonly byte[] Arm64Nop = [0x1F, 0x20, 0x03, 0xD5];
    private static readonly byte[] StpXzrXzrX19Offset40 = [0x7F, 0x7E, 0x04, 0xA9];
    private static readonly byte[] StrXzrX19Offset50 = [0x7F, 0x2A, 0x00, 0xF9];

    private sealed class EndpointSite
    {
        public string Group { get; set; }
        public long Adrp { get; set; }
        public long Add { get; set; }
        public int Rd { get; set; }
        public long OriginalVm { get; set; }
        public string Tail { get; set; }
    }

    private static readonly EndpointSite[] EndpointSites =
    [
        new() { Group = "xboxlive", Adrp = 0xB406CC, Add = 0xB406D0, Rd = 8, OriginalVm = 0x1041973C4, Tail = "clubaccounts.xboxlive.com" },
        new() { Group = "xboxlive", Adrp = 0xB4072C, Add = 0xB40730, Rd = 8, OriginalVm = 0x1041973E6, Tail = "avty.xboxlive.com" },
        new() { Group = "xboxlive", Adrp = 0xB40784, Add = 0xB40788, Rd = 8, OriginalVm = 0x104197400, Tail = "comments.xboxlive.com" },
        new() { Group = "xboxlive", Adrp = 0xB407D8, Add = 0xB407DC, Rd = 8, OriginalVm = 0x10419741E, Tail = "clubpresence.xboxlive.com" },
        new() { Group = "xboxlive", Adrp = 0xB40824, Add = 0xB40828, Rd = 8, OriginalVm = 0x104197440, Tail = "clubhub.xboxlive.com" },
        new() { Group = "xboxlive", Adrp = 0xB40880, Add = 0xB40884, Rd = 8, OriginalVm = 0x10419745D, Tail = "clubmoderation.xboxlive.com/" },
        new() { Group = "xboxlive", Adrp = 0xB408D8, Add = 0xB408DC, Rd = 8, OriginalVm = 0x104197482, Tail = "reputation.xboxlive.com/" },
        new() { Group = "xboxlive", Adrp = 0xB4091C, Add = 0xB40920, Rd = 8, OriginalVm = 0x1041974A3, Tail = "mediahub.xboxlive.com" },
        new() { Group = "xboxlive", Adrp = 0xB4096C, Add = 0xB40970, Rd = 8, OriginalVm = 0x1041974C1, Tail = "clubprofile.xboxlive.com" },
        new() { Group = "xboxlive", Adrp = 0xB409BC, Add = 0xB409C0, Rd = 8, OriginalVm = 0x1041974E2, Tail = "userposts.xboxlive.com" },
        new() { Group = "xboxlive", Adrp = 0xB654E0, Add = 0xB654E4, Rd = 8, OriginalVm = 0x1041976B8, Tail = "xforge.xboxlive.com/" },
        new() { Group = "xboxab", Adrp = 0xB6359C, Add = 0xB635A0, Rd = 8, OriginalVm = 0x104197696, Tail = "www.xboxab.com" },
        new() { Group = "playfab", Adrp = 0xDAFA5C, Add = 0xDAFA60, Rd = 3, OriginalVm = 0x10419FCFE, Tail = "playfab.com" },
        new() { Group = "playfab", Adrp = 0xDAFAA4, Add = 0xDAFAA8, Rd = 3, OriginalVm = 0x10419FD12, Tail = "playfab.com/6AF55D1D10B42870/" },
        new() { Group = "playfab", Adrp = 0xDAFAE4, Add = 0xDAFAE8, Rd = 3, OriginalVm = 0x10419FD38, Tail = "playfab.com/B63A0803D3653643/" },
        // PlayFab title API, built as "https://" + titleId + ".playfabapi.com" + path. Only the "https://" is replaced,
        // so requests go to <scheme>://<hostname>/<titleId>.playfabapi.com/<path>.
        new() { Group = "playfab", Adrp = 0x6D66A8, Add = 0x6D66AC, Rd = 0, OriginalVm = 0x10418472F, Tail = "" },
        new() { Group = "playfab", Adrp = 0xB668A8, Add = 0xB668AC, Rd = 0, OriginalVm = 0x10418472F, Tail = "" },
        new() { Group = "playfab", Adrp = 0x259E628, Add = 0x259E62C, Rd = 1, OriginalVm = 0x10418472F, Tail = "" },
    ];

    private static void PatchServiceEndpoints(byte[] data, string scheme, string hostname, bool xboxlive, bool xboxab, bool playfab, string? xboxliveScheme = null, string? xboxliveHostname = null, string? xboxabScheme = null, string? xboxabHostname = null, string? playfabScheme = null, string? playfabHostname = null)
    {
        var enabled = new List<EndpointSite>();

        foreach (var site in EndpointSites)
        {
            bool include = site.Group switch
            {
                "xboxlive" => xboxlive,
                "xboxab" => xboxab,
                "playfab" => playfab,
                _ => false,
            };

            if (!include)
            {
                continue;
            }

            var adrp = BitConverter.ToUInt32(data, (int)site.Adrp);
            var add = BitConverter.ToUInt32(data, (int)site.Add);
            var pc = site.Adrp + 0x100000000L;
            var pcPage = pc & ~0xFFFL;
            long immlo = (adrp >> 29) & 3;
            long immhi = (adrp >> 5) & 0x7FFFF;
            long imm = (immhi << 2) | immlo;
            if ((imm & 0x100000) != 0)
            {
                imm -= 0x200000;
            }

            var targetPage = pcPage + (imm << 12);
            var rd = (int)(adrp & 0x1F);
            var rn = (int)((add >> 5) & 0x1F);
            long imm12 = (add >> 10) & 0xFFF;
            var valid = (adrp & 0x9F000000) == 0x90000000
                && (add & 0xFF800000) == 0x91000000
                && rd == site.Rd && rn == site.Rd
                && (targetPage + imm12) == site.OriginalVm;
            if (!valid)
            {
                throw new InvalidDataException($"Unexpected bytes at service endpoint site 0x{site.Adrp:X}, the binary may be different from the supported version");
            }

            enabled.Add(site);
        }

        var cursor = MainSlotAreaOffset;
        var slotVm = new Dictionary<long, long>();
        foreach (var site in enabled)
        {
            var siteScheme = site.Group switch
            {
                "xboxlive" => xboxliveScheme ?? scheme,
                "xboxab" => xboxabScheme ?? scheme,
                "playfab" => playfabScheme ?? scheme,
                _ => scheme,
            };
            var siteHostname = site.Group switch
            {
                "xboxlive" => xboxliveHostname ?? hostname,
                "xboxab" => xboxabHostname ?? hostname,
                "playfab" => playfabHostname ?? hostname,
                _ => hostname,
            };

            var bytes = Encoding.ASCII.GetBytes($"{siteScheme}://{siteHostname}/{site.Tail}\0");
            if (bytes.Length > MainSlotAreaOffset + MainSlotAreaSize - cursor)
            {
                throw new InvalidDataException("Service endpoint redirect strings are too long for the available free space");
            }

            Array.Copy(bytes, 0, data, cursor, bytes.Length);
            slotVm[site.Adrp] = cursor + 0x100000000L;
            cursor += bytes.Length;
        }

        foreach (var site in enabled)
        {
            var targetVm = slotVm[site.Adrp];
            Array.Copy(EncodeAdrp(site.Adrp + 0x100000000L, site.Rd, targetVm & ~0xFFFL), 0, data, site.Adrp, 4);
            Array.Copy(EncodeAddImm(site.Rd, site.Rd, targetVm & 0xFFF), 0, data, site.Add, 4);
        }

        if (xboxlive)
        {
            PatchMultiplayerAuth(data, xboxliveScheme ?? scheme, xboxliveHostname ?? hostname, ref cursor);
        }
    }

    private static void PatchMultiplayerAuth(byte[] data, string scheme, string hostname, ref long cursor)
    {
        var actualRealmsGate = new byte[RealmsApiGateOriginal.Length];
        Array.Copy(data, RealmsApiGateAddress, actualRealmsGate, 0, actualRealmsGate.Length);
        if (!actualRealmsGate.SequenceEqual(RealmsApiGateOriginal))
        {
            throw new InvalidDataException($"Unexpected bytes at RealmsAPI gate site 0x{RealmsApiGateAddress:X} (found {Convert.ToHexString(actualRealmsGate)}, expected {Convert.ToHexString(RealmsApiGateOriginal)}), the binary may be different from the supported version");
        }

        var actualUserAuthRealmsGate = new byte[UserAuthRealmsApiGateOriginal.Length];
        Array.Copy(data, UserAuthRealmsApiGateAddress, actualUserAuthRealmsGate, 0, actualUserAuthRealmsGate.Length);
        if (!actualUserAuthRealmsGate.SequenceEqual(UserAuthRealmsApiGateOriginal))
        {
            throw new InvalidDataException($"Unexpected bytes at UserAuthentication RealmsAPI gate site 0x{UserAuthRealmsApiGateAddress:X} (found {Convert.ToHexString(actualUserAuthRealmsGate)}, expected {Convert.ToHexString(UserAuthRealmsApiGateOriginal)}), the binary may be different from the supported version");
        }

        var actualInit = new byte[MultiplayerAuthInitOriginal.Length];
        Array.Copy(data, MultiplayerAuthInitAddress, actualInit, 0, actualInit.Length);
        if (!actualInit.SequenceEqual(MultiplayerAuthInitOriginal))
        {
            throw new InvalidDataException($"Unexpected bytes at multiplayer auth init site 0x{MultiplayerAuthInitAddress:X} (found {Convert.ToHexString(actualInit)}, expected {Convert.ToHexString(MultiplayerAuthInitOriginal)}), the binary may be different from the supported version");
        }

        var actualRootKeyCheck = new byte[WebTokenRootKeyCheckOriginal.Length];
        Array.Copy(data, WebTokenRootKeyCheckAddress, actualRootKeyCheck, 0, actualRootKeyCheck.Length);
        if (!actualRootKeyCheck.SequenceEqual(WebTokenRootKeyCheckOriginal))
        {
            throw new InvalidDataException($"Unexpected bytes at WebToken root key check site 0x{WebTokenRootKeyCheckAddress:X} (found {Convert.ToHexString(actualRootKeyCheck)}, expected {Convert.ToHexString(WebTokenRootKeyCheckOriginal)}), the binary may be different from the supported version");
        }

        var urlBytes = Encoding.ASCII.GetBytes($"{scheme}://{hostname}/multiplayer.minecraft.net/\0");
        if (urlBytes.Length > MainSlotAreaOffset + MainSlotAreaSize - cursor)
        {
            throw new InvalidDataException("Multiplayer auth redirect string is too long for the available free space");
        }

        Array.Copy(urlBytes, 0, data, cursor, urlBytes.Length);
        var urlVm = cursor + 0x100000000L;
        cursor += urlBytes.Length;

        long patchOffset = MultiplayerAuthInitAddress;
        void WriteInsn(byte[] insn)
        {
            Array.Copy(insn, 0, data, patchOffset, 4);
            patchOffset += 4;
        }

        WriteInsn(EncodeAddImm(0, 19, 0x28));
        WriteInsn(EncodeAdrp(patchOffset + 0x100000000L, 1, urlVm & ~0xFFFL));
        WriteInsn(EncodeAddImm(1, 1, urlVm & 0xFFF));
        WriteInsn(EncodeBl(patchOffset + 0x100000000L, StdStringAssignCStrStubVm));
        WriteInsn(StpXzrXzrX19Offset40);
        WriteInsn(StrXzrX19Offset50);
        WriteInsn(EncodeAddImm(0, 19, 0x40));
        WriteInsn(EncodeAdrp(patchOffset + 0x100000000L, 1, urlVm & ~0xFFFL));
        WriteInsn(EncodeAddImm(1, 1, urlVm & 0xFFF));
        WriteInsn(EncodeBl(patchOffset + 0x100000000L, StdStringAssignCStrStubVm));

        while (patchOffset < MultiplayerAuthInitEndAddress)
        {
            WriteInsn(Arm64Nop);
        }

        Array.Copy(Arm64Nop, 0, data, RealmsApiGateAddress, Arm64Nop.Length);
        Array.Copy(Arm64Nop, 0, data, UserAuthRealmsApiGateAddress, Arm64Nop.Length);
        Array.Copy(Arm64Nop, 0, data, WebTokenRootKeyCheckAddress, Arm64Nop.Length);
    }

    private static byte[] EncodeBl(long pcVm, long targetVm)
    {
        var delta = (targetVm - pcVm) >> 2;
        if (delta < -0x2000000 || delta > 0x1FFFFFF)
        {
            throw new InvalidDataException($"BL out of range: 0x{pcVm:X} -> 0x{targetVm:X}");
        }

        uint insn = 0x94000000u | (uint)(delta & 0x03FFFFFF);
        return BitConverter.GetBytes(insn);
    }

    private static byte[] EncodeAdrp(long pcVm, int rd, long targetPage)
    {
        var pcPage = pcVm & ~0xFFFL;
        var delta = (targetPage - pcPage) >> 12;
        if (delta < -0x80000 || delta > 0x7FFFF)
        {
            throw new InvalidDataException($"ADRP out of range: 0x{pcVm:X} -> 0x{targetPage:X}");
        }

        var immlo = delta & 3;
        var immhi = (delta >> 2) & 0x7FFFF;
        var insn = 0x90000000u | ((uint)immhi << 5) | ((uint)immlo << 29) | (uint)rd;
        return BitConverter.GetBytes(insn);
    }

    private static byte[] EncodeAddImm(int rd, int rn, long imm12)
    {
        uint insn = 0x91000000u | ((uint)imm12 << 10) | ((uint)rn << 5) | (uint)rd;
        return BitConverter.GetBytes(insn);
    }

    private static string PatchAppNameText(string text, string newName)
    {
        string escaped = newName.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");

        foreach (var keyName in new[] { "CFBundleDisplayName", "CFBundleName" })
        {
            string keyTag = $"<key>{keyName}</key>";
            int keyIdx = text.IndexOf(keyTag, StringComparison.Ordinal);
            while (keyIdx >= 0)
            {
                int open = text.IndexOf("<string>", keyIdx + keyTag.Length, StringComparison.Ordinal);
                int close = text.IndexOf("</string>", open, StringComparison.Ordinal);
                if (open < 0 || close < 0)
                    break;

                int valueStart = open + "<string>".Length;
                text = text.Substring(0, valueStart) + escaped + text.Substring(close);
                keyIdx = text.IndexOf(keyTag, close, StringComparison.Ordinal);
            }
        }

        return text;
    }

    private static void GlobalReplaceBytes(byte[] data, byte[] search, byte[] replace)
    {
        for (int i = 0; i <= data.Length - search.Length; i++)
        {
            bool found = true;
            for (int j = 0; j < search.Length; j++)
            {
                if (data[i + j] != search[j])
                {
                    found = false;
                    break;
                }
            }
            if (found)
            {
                Array.Copy(replace, 0, data, i, replace.Length);
                i += replace.Length - 1;
            }
        }
    }

    private static bool IsDirectChildEntry(string fullName, string prefix, string child)
    {
        if (fullName.Length <= prefix.Length || !fullName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return false;

        string relative = fullName.Substring(prefix.Length);
        return relative.StartsWith(child, StringComparison.OrdinalIgnoreCase);
    }

#pragma warning disable CS8618
    public sealed class Options
    {
        public bool Autonomous { get; set; }
        public string InIpa { get; set; }
        public string OutIpa { get; set; }
        public int Protocol { get; set; }
        public string Hostname { get; set; }
        public int LocatorProtocol { get; set; }
        public string LocatorHostname { get; set; }
        public int? XalProtocol { get; set; }
        public string XalHostname { get; set; }
        public int? PlayfabApiProtocol { get; set; }
        public string PlayfabApiHostname { get; set; }
        public int? XboxABProtocol { get; set; }
        public string XboxABHostname { get; set; }
        public int? XboxLiveProtocol { get; set; }
        public string XboxLiveHostname { get; set; }
        public string AppName { get; set; }
        public string DecodedDir { get; set; } = "IpaDecoded";
        public bool ChangeLocatorAddress { get; set; } = true;
        public bool ChangeXalAuthAddress { get; set; } = true;
        public bool ForceInAppWebView { get; set; } = true;
        public bool ForceInteractiveSignIn { get; set; } = true;
        public bool ChangePlayfabApiAddress { get; set; } = true;
        public bool ChangeXboxABAddress { get; set; } = true;
        public bool ChangeXboxLiveAddress { get; set; } = true;
        public bool DisableSunsetTimeCheck { get; set; } = true;
        public bool DisableSpeedLimit { get; set; } = false;
        public bool ChangeAppName { get; set; } = true;
        public bool RemoveDrm { get; set; } = true;
        public bool ChangeSkinPackKey { get; set; } = true;
        public string SkinPackKey { get; set; } = Patcher.DefaultSkinPackKey;
    }
#pragma warning restore CS8618
}
