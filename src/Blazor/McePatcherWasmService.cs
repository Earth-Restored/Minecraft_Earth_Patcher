using MCEPatcher.Core;
using Serilog;

namespace MCEPatcher.Blazor;

public interface IMcePatcherWasmService
{
    event Action<string>? StepChanged;
    event Action<double>? ProgressChanged;
    event Action<string>? LogReceived;

    Task<bool> PatchApkAsync(
        SelectedBrowserFile apkFile,
        SelectedBrowserFile? resourcePackFile,
        WasmServerConfig config,
        string outputFileName = "Solace.apk",
        CancellationToken cancellationToken = default);

    Task<bool> PatchIpaAsync(
        SelectedBrowserFile ipaFile,
        WasmServerConfig config,
        string outputFileName = "Solace.ipa",
        CancellationToken cancellationToken = default);

    Task TriggerDownloadAsync(string fileName);
}

public sealed class McePatcherWasmService : IMcePatcherWasmService, IDisposable
{
    private readonly McePatcherJsInterop _js;

    public event Action<string>? StepChanged;
    public event Action<double>? ProgressChanged;
    public event Action<string>? LogReceived;

    public McePatcherWasmService(McePatcherJsInterop js)
    {
        _js = js;
        _js.WorkerLogReceived += HandleWorkerLog;
        PatchProgress.StepStarted += HandleStepStarted;
        PatchProgress.ProgressChanged += HandleProgressChanged;
    }

    private void HandleWorkerLog(string msg) => LogReceived?.Invoke(msg);
    private void HandleStepStarted(string step) => StepChanged?.Invoke(step);
    private void HandleProgressChanged(double progress) => ProgressChanged?.Invoke(progress);

    public async Task<bool> PatchApkAsync(
        SelectedBrowserFile apkFile,
        SelectedBrowserFile? resourcePackFile,
        WasmServerConfig config,
        string outputFileName = "Solace.apk",
        CancellationToken cancellationToken = default)
    {
        var workRoot = Path.Combine(Path.GetTempPath(), $"mcep_apk_{Guid.NewGuid():N}");
        Directory.CreateDirectory(workRoot);

        try
        {
            var localInApk = Path.Combine(workRoot, "input.apk");
            var localOutApk = Path.Combine(workRoot, "output.apk");

            PatchProgress.BeginStep("Reading APK into browser storage");
            await _js.CopyBrowserFileToLocalPathAsync(apkFile, localInApk, p => PatchProgress.ReportProgress(p), cancellationToken);

            string? localResourcePackPath = null;
            if (resourcePackFile is not null)
            {
                PatchProgress.BeginStep("Reading resource pack");
                localResourcePackPath = Path.Combine(workRoot, "resourcepack.zip");
                await _js.CopyBrowserFileToLocalPathAsync(resourcePackFile, localResourcePackPath, p => PatchProgress.ReportProgress(p), cancellationToken);
            }

            var locatorProto = config.LocatorProtocol == PatchProtocol.Http ? "http" : "https";
            var loginProto = config.LoginServerProtocol == PatchProtocol.Http ? "http" : "https";

            var patches = new List<string>
            {
                "fix-official-msa-login-after-signature-change",
                "disable-sunset-time-check",
                "disable-license-check",
                "disable-telemetry",
                "disable-msa-login-signature-validation",
                "change-locator-address",
                "change-app-name",
                "change-package-name",
                "change-msa-login-address",
                "change-playfab-address",
                "change-xboxab-address",
                "change-xboxlive-address-base",
                "change-xboxlive-address-extra",
                "change-skin-pack-key",
                "add-arcore-apikey"
            };

            var variables = new List<string>
            {
                $"locatorprotocol={locatorProto}://",
                $"locatorhostname={config.LocatorHostname}",
                $"app_name={config.AppName}",
                $"app_name_short={config.AppNameShort}",
                $"package_name={config.PackageName}",
                $"liveprotocol={loginProto}://{config.LoginServerHostname}/",
                "livehostname=live.com",
                $"playfabprotocol={loginProto}://{config.LoginServerHostname}/",
                "playfabhostname=playfabapi.com",
                $"xboxabprotocol={loginProto}://{config.LoginServerHostname}/",
                "xboxabhostname=xboxab.com",
                $"xboxliveprotocol={loginProto}://{config.LoginServerHostname}/",
                "xboxlivehostname=xboxlive.com",
                $"skinpackkey={config.SkinPackKey}",
            };

            var options = new ApkProcessor.Options
            {
                InApk = localInApk,
                OutApk = localOutApk,
                ResourcePack = localResourcePackPath,
                DecodedDir = Path.Combine(workRoot, "decoded"),
                AndroidOSVersion = config.AndroidOSVersion,
                Patches = patches,
                Variables = variables,
                ArCoreArchiveStreamProvider = config.ArCoreArchiveStreamProvider,
            };

            var toolService = new WasmApkToolService(_js, localInApk, config);
            bool ok = await ApkProcessor.Run(options, toolService);
            if (ok)
            {
                // Delete input & decoded temp files before creating download Blob to keep peak RAM low
                if (File.Exists(localInApk)) File.Delete(localInApk);
                if (Directory.Exists(options.DecodedDir)) Directory.Delete(options.DecodedDir, true);

                PatchProgress.BeginStep("Preparing download");
                await _js.PrepareLocalFileForDownloadAsync(localOutApk, "application/vnd.android.package-archive", p => PatchProgress.ReportProgress(p), cancellationToken);
            }
            return ok;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "APK patching failed in WASM");
            LogReceived?.Invoke($"ERROR: {ex.Message}");
            return false;
        }
        finally
        {
            try
            {
                if (Directory.Exists(workRoot))
                    Directory.Delete(workRoot, true);
            }
            catch
            {
            }
        }
    }

    public async Task<bool> PatchIpaAsync(
        SelectedBrowserFile ipaFile,
        WasmServerConfig config,
        string outputFileName = "Solace.ipa",
        CancellationToken cancellationToken = default)
    {
        var workRoot = Path.Combine(Path.GetTempPath(), $"mcep_ipa_{Guid.NewGuid():N}");
        Directory.CreateDirectory(workRoot);

        try
        {
            var localInIpa = Path.Combine(workRoot, "input.ipa");
            var localOutIpa = Path.Combine(workRoot, "output.ipa");

            PatchProgress.BeginStep("Reading IPA into browser storage");
            await _js.CopyBrowserFileToLocalPathAsync(ipaFile, localInIpa, p => PatchProgress.ReportProgress(p), cancellationToken);

            var options = new IpaProcessor.Options
            {
                Autonomous = true,
                InIpa = localInIpa,
                OutIpa = localOutIpa,
                Protocol = (int)config.LoginServerProtocol,
                Hostname = config.LoginServerHostname,
                LocatorProtocol = (int)config.LocatorProtocol,
                LocatorHostname = config.LocatorHostname,
                AppName = config.AppName,
                ChangeLocatorAddress = true,
                ChangeXalAuthAddress = true,
                ForceInAppWebView = true,
                ForceInteractiveSignIn = true,
                ChangePlayfabApiAddress = true,
                ChangeXboxABAddress = true,
                ChangeXboxLiveAddress = true,
                DisableSunsetTimeCheck = true,
                DisableSpeedLimit = config.DisableSpeedLimit,
                ChangeAppName = true,
                RemoveDrm = true,
                ChangeSkinPackKey = true,
                SkinPackKey = config.SkinPackKey,
            };

            await using var inStream = new FileStream(localInIpa, FileMode.Open, FileAccess.Read, FileShare.Read);
            await using var outStream = new FileStream(localOutIpa, FileMode.Create, FileAccess.ReadWrite, FileShare.None);

            bool ok = await IpaProcessor.RunAsync(inStream, outStream, options, cancellationToken);
            if (!ok)
                return false;

            await outStream.FlushAsync(cancellationToken);
            outStream.Close();
            inStream.Close();

            PatchProgress.BeginStep("Preparing download");
            await _js.PrepareLocalFileForDownloadAsync(localOutIpa, "application/octet-stream", p => PatchProgress.ReportProgress(p), cancellationToken);
            return true;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "IPA patching failed in WASM");
            LogReceived?.Invoke($"ERROR: {ex.Message}");
            return false;
        }
        finally
        {
            try
            {
                if (Directory.Exists(workRoot))
                    Directory.Delete(workRoot, true);
            }
            catch
            {
            }
        }
    }

    public Task TriggerDownloadAsync(string fileName)
        => _js.TriggerPendingDownloadAsync(fileName);

    public void Dispose()
    {
        _js.WorkerLogReceived -= HandleWorkerLog;
        PatchProgress.StepStarted -= HandleStepStarted;
        PatchProgress.ProgressChanged -= HandleProgressChanged;
    }
}
