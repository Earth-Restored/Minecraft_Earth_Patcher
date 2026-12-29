using MCEPatcher.Core;
using Serilog;
using Serilog.Events;

namespace MCEPatcher.Blazor;

public sealed class McePatcherWasmService : IDisposable
{
    private static bool _serilogConfigured;
    private readonly McePatcherJsInterop _js;
    private readonly List<WasmPatchStep> _steps = [];
    private WasmPatchStep? _currentStep;

    public IReadOnlyList<WasmPatchStep> Steps => _steps;
    public bool IsRunning { get; private set; }
    public bool IsFinished { get; private set; }
    public bool IsSuccess { get; private set; }
    public bool HasPendingDownload { get; private set; }
    public string? ErrorMessage { get; private set; }

    public event Action? StateChanged;

    public McePatcherWasmService(McePatcherJsInterop js)
    {
        _js = js;
        EnsureSerilogSink();

        _js.WorkerLogReceived += HandleWorkerLog;
        _js.WorkerProgressReceived += HandleProgressChanged;
        WasmSerilogSink.LogEmitted += HandleSerilogLine;
        PatchProgress.StepStarted += HandleStepStarted;
        PatchProgress.ProgressChanged += HandleProgressChanged;
    }

    private static void EnsureSerilogSink()
    {
        if (_serilogConfigured)
        {
            return;
        }

        _serilogConfigured = true;
        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Debug()
            .WriteTo.Sink(new WasmSerilogSink())
            .CreateLogger();
    }

    private void HandleStepStarted(string title)
    {
        if (!IsRunning)
        {
            return;
        }

        StartStep(title);
    }

    private void HandleProgressChanged(double fraction)
    {
        if (!IsRunning || _currentStep is null)
        {
            return;
        }

        _currentStep.Progress = fraction;
        StateChanged?.Invoke();
    }

    private void HandleWorkerLog(string message, LogEventLevel level)
    {
        if (!IsRunning)
        {
            return;
        }

        (_currentStep ?? StartStep("Preparing")).AddLog(new WasmLogLine(message, level, DateTimeOffset.Now));
        StateChanged?.Invoke();
    }

    private void HandleSerilogLine(WasmLogLine line)
    {
        if (!IsRunning)
        {
            return;
        }

        (_currentStep ?? StartStep("Preparing")).AddLog(line);
        StateChanged?.Invoke();
    }

    private WasmPatchStep StartStep(string title)
    {
        if (_currentStep is not null)
        {
            _currentStep.Complete(true);
        }

        var step = new WasmPatchStep(title);
        _steps.Add(step);
        _currentStep = step;
        StateChanged?.Invoke();
        return step;
    }

    private void BeginRun()
    {
        _steps.Clear();
        _currentStep = null;
        IsRunning = true;
        IsFinished = false;
        IsSuccess = false;
        HasPendingDownload = false;
        ErrorMessage = null;
        StateChanged?.Invoke();
    }

    private void FinishRun(bool success, string? errorMessage = null)
    {
        _currentStep?.Complete(success);
        IsRunning = false;
        IsFinished = true;
        IsSuccess = success;
        HasPendingDownload = success;
        ErrorMessage = errorMessage;
        StateChanged?.Invoke();
    }

    public async Task<bool> VerifyApkHashAsync(SelectedBrowserFile apkFile, Action<double>? onProgress = null, CancellationToken cancellationToken = default)
        => string.Equals(await _js.ComputeFileSha256HexAsync(apkFile, onProgress, cancellationToken), ApkProcessor.ApkHash, StringComparison.OrdinalIgnoreCase);

    public async Task<bool> VerifyResourcePackHashAsync(SelectedBrowserFile resourcePackFile, Action<double>? onProgress = null, CancellationToken cancellationToken = default)
        => string.Equals(await _js.ComputeFileSha256HexAsync(resourcePackFile, onProgress, cancellationToken), ApkProcessor.ResourcePackHash, StringComparison.OrdinalIgnoreCase);

    public async Task<bool> VerifyIpaHashAsync(SelectedBrowserFile ipaFile, Action<double>? onProgress = null, CancellationToken cancellationToken = default)
        => string.Equals(await _js.ComputeFileSha256HexAsync(ipaFile, onProgress, cancellationToken), IpaProcessor.IpaHash, StringComparison.OrdinalIgnoreCase);

    public async Task<bool> PatchApkAsync(SelectedBrowserFile apkFile, SelectedBrowserFile? resourcePackFile, WasmServerConfig config, CancellationToken cancellationToken = default)
    {
        BeginRun();
        var workRoot = Path.Combine(Path.GetTempPath(), $"mcep_apk_{Guid.NewGuid():N}");
        Directory.CreateDirectory(workRoot);

        try
        {
            var localInApk = Path.Combine(workRoot, "input.apk");
            var localOutApk = Path.Combine(workRoot, "output.apk");

            PatchProgress.BeginStep("Reading APK");
            await _js.CopyBrowserFileToLocalPathAsync(apkFile, localInApk, p => PatchProgress.ReportProgress(p), cancellationToken);

            string? localResourcePackPath = null;
            if (resourcePackFile is not null)
            {
                PatchProgress.BeginStep("Reading resource pack");
                localResourcePackPath = Path.Combine(workRoot, "resourcepack.zip");
                await _js.CopyBrowserFileToLocalPathAsync(resourcePackFile, localResourcePackPath, p => PatchProgress.ReportProgress(p), cancellationToken);
            }

            var locatorProtocol = config.LocatorProtocol is PatchProtocol.Http ? "http" : "https";
            var loginProtocol = config.LoginServerProtocol is PatchProtocol.Http ? "http" : "https";

            var patches = new List<string>
            {
                "fix-official-msa-login-after-signature-change",
                "add-account-picker-remove-button",
                "remove-sunset-notice-and-persist-safety-warning",
                "fix-ar-session-exit",
                "fix-arcore-session-race",
                "fix-qr-scanner",
                "fix-qr-permission-context",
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
                "change-multiplayer-auth",
                "change-skin-pack-key",
                "add-arcore-apikey"
            };

            if (config.LocatorProtocol is PatchProtocol.Http || config.LoginServerProtocol is PatchProtocol.Http)
            {
                patches.Add("allow-http");
            }

            var variables = new List<string>
            {
                $"locatorprotocol={locatorProtocol}://",
                $"locatorhostname={config.LocatorHostname}",
                $"app_name={config.AppName}",
                $"app_name_short={config.AppNameShort}",
                $"package_name={config.PackageName}",
                $"liveprotocol={loginProtocol}://{config.LoginServerHostname}/",
                "livehostname=live.com",
                $"playfabprotocol={loginProtocol}://{config.LoginServerHostname}/",
                "playfabhostname=playfabapi.com",
                $"xboxabprotocol={loginProtocol}://{config.LoginServerHostname}/",
                "xboxabhostname=xboxab.com",
                $"xboxliveprotocol={loginProtocol}://{config.LoginServerHostname}/",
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
            var ok = await ApkProcessor.Run(options, toolService);
            if (!ok)
            {
                FinishRun(false, "APK patching failed. Expand the failed step for details.");
                return false;
            }

            if (File.Exists(localInApk))
            {
                File.Delete(localInApk);
            }

            if (Directory.Exists(options.DecodedDir))
            {
                Directory.Delete(options.DecodedDir, true);
            }

            PatchProgress.BeginStep("Preparing download");
            await _js.PrepareLocalFileForDownloadAsync(localOutApk, "application/vnd.android.package-archive", progress => PatchProgress.ReportProgress(progress), cancellationToken);

            FinishRun(true);
            return true;
        }
        catch (Exception exception)
        {
            Log.Error(exception, "APK patching failed in WASM");
            FinishRun(false, exception.Message);
            return false;
        }
        finally
        {
            try
            {
                if (Directory.Exists(workRoot))
                {
                    Directory.Delete(workRoot, true);
                }
            }
            catch
            {
            }
        }
    }

    public async Task<bool> PatchIpaAsync(SelectedBrowserFile ipaFile, WasmServerConfig config, CancellationToken cancellationToken = default)
    {
        BeginRun();
        var workRoot = Path.Combine(Path.GetTempPath(), $"mcep_ipa_{Guid.NewGuid():N}");
        Directory.CreateDirectory(workRoot);

        try
        {
            var localInIpa = Path.Combine(workRoot, "input.ipa");
            var localOutIpa = Path.Combine(workRoot, "output.ipa");

            PatchProgress.BeginStep("Reading IPA");
            await _js.CopyBrowserFileToLocalPathAsync(ipaFile, localInIpa, progress => PatchProgress.ReportProgress(progress), cancellationToken);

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

            await using (var inStream = new FileStream(localInIpa, FileMode.Open, FileAccess.Read, FileShare.Read))
            await using (var outStream = new FileStream(localOutIpa, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
            {
                var ok = await IpaProcessor.RunAsync(inStream, outStream, options, cancellationToken);

                if (!ok)
                {
                    FinishRun(false, "IPA patching failed. Expand the failed step for details.");
                    return false;
                }
            }

            if (File.Exists(localInIpa))
            {
                File.Delete(localInIpa);
            }

            PatchProgress.BeginStep("Preparing download");
            await _js.PrepareLocalFileForDownloadAsync(localOutIpa, "application/octet-stream", progress => PatchProgress.ReportProgress(progress), cancellationToken);

            FinishRun(true);
            return true;
        }
        catch (Exception exception)
        {
            Log.Error(exception, "IPA patching failed in WASM");
            FinishRun(false, exception.Message);
            return false;
        }
        finally
        {
            try
            {
                if (Directory.Exists(workRoot))
                {
                    Directory.Delete(workRoot, true);
                }
            }
            catch
            {
            }
        }
    }

    public Task TriggerDownloadAsync(string fileName)
        => _js.TriggerPendingDownloadAsync(fileName);

    public string GetAllLogsText()
        => string.Join("\n\n", _steps.Select(step => $"===== {step.Title} =====\n{step.GetLogText()}"));

    public void Dispose()
    {
        _js.WorkerLogReceived -= HandleWorkerLog;
        _js.WorkerProgressReceived -= HandleProgressChanged;
        WasmSerilogSink.LogEmitted -= HandleSerilogLine;
        PatchProgress.StepStarted -= HandleStepStarted;
        PatchProgress.ProgressChanged -= HandleProgressChanged;
    }
}
