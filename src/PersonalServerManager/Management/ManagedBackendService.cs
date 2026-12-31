using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using PersonalServerManager.CreativeWriting;
using PersonalServerManager.Hydrus;
using PersonalServerManager.Llm;
using PersonalServerManager.RandomPlot;
using PersonalServerManager.Stash;
using PersonalServerManager.SwarmUI;
using PersonalServerManager.Tools;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace PersonalServerManager.Management;

public sealed record ManagedBackendStatus(string Message, bool IsRunning);

public sealed class ManagedBackendService(
    IStashInstanceStore stashStore,
    IHydrusInstanceStore hydrusStore,
    ILogger<ManagedBackendService> logger,
    ISwarmUIInstanceStore? swarmStore = null,
    Func<ProcessStartInfo, Process?>? launchProcess = null,
    IRandomPlotInstanceStore? randomPlotStore = null,
    string? randomPlotDataRoot = null,
    ICwsInstanceStore? cwsStore = null,
    IToolInstanceStore? toolStore = null,
    ILlmConfigurationStore? llmStore = null,
    ToolLlmAccess? toolLlmAccess = null) : BackgroundService
{
    private static readonly string SwarmUIExecutable = Path.Combine("src", "bin", "live_release", "SwarmUI.exe");

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<Guid, Process> _owned = [];
    private readonly ConcurrentDictionary<Guid, ManagedBackendStatus> _statuses = new();
    private bool _stopping;

    public ManagedBackendStatus GetStatus(Guid instanceId) =>
        _statuses.GetValueOrDefault(instanceId, new("Stopped", false));

    public static void ValidateStashInstance(StashInstance instance)
    {
        if (!instance.IsManaged) return;
        ValidateFolder(instance.InstallationFolder!, "stash-win.exe");
        ValidatePort(instance.Port);
        var root = new Uri($"http://127.0.0.1:{instance.Port}/");
        if (instance.WebUiUrl != root || instance.GraphQlEndpoint != new Uri(root, "graphql"))
            throw new InvalidDataException("Managed Stash URLs must match http://127.0.0.1:{port}/ and /graphql.");
    }

    public static void ValidateHydrusInstance(HydrusInstance instance)
    {
        if (!instance.IsManaged) return;
        ValidateFolder(instance.InstallationFolder!, "hydrus_client.exe");
        HydrusClient.ValidateEndpoint(instance.ApiEndpoint);
        if (string.IsNullOrWhiteSpace(instance.ApiKey))
            throw new InvalidDataException("Managed Hydrus requires a user-configured API URL and API key.");
    }

    public static void ValidateSwarmUIInstance(SwarmUIInstance instance)
    {
        if (!instance.IsManaged) return;
        ValidateFolder(instance.InstallationFolder!, SwarmUIExecutable);
        ValidatePort(instance.Port);
        if (instance.BaseUrl != new Uri($"http://127.0.0.1:{instance.Port}/"))
            throw new InvalidDataException("Managed SwarmUI URL must match http://127.0.0.1:{port}/.");
    }

    public static void ValidateCwsInstance(CwsInstance instance)
    {
        if (!instance.IsManaged) return;
        ValidateFolder(instance.InstallationFolder!, CwsInstance.ExecutableName);
        if (!instance.WebUiUrl.IsLoopback || instance.WebUiUrl.Scheme != Uri.UriSchemeHttp)
            throw new InvalidDataException("Managed Creative Writing Snippets web UI URL must be a loopback HTTP URL.");
        if (!instance.McpUrl.IsLoopback || instance.McpUrl.Scheme != Uri.UriSchemeHttp)
            throw new InvalidDataException("Managed Creative Writing Snippets MCP URL must be a loopback HTTP URL.");
    }

    public static void ValidateToolInstance(ToolInstance instance)
    {
        if (!instance.IsManaged) return;
        ValidateFolder(instance.InstallationFolder!, instance.Definition.ExecutableName);
        ValidatePort(instance.Port);
        if (instance.BaseUrl != new Uri($"http://127.0.0.1:{instance.Port}/"))
            throw new InvalidDataException($"Managed {instance.Definition.Name} URL must match http://127.0.0.1:{{port}}/.");
    }

    public static string UpdateStashConfigPort(string yaml, int port)
    {
        ValidatePort(port);
        var document = new YamlStream();
        try
        {
            document.Load(new StringReader(yaml));
            if (document.Documents.Count == 0)
                document.Add(new YamlDocument(new YamlMappingNode()));
            if (document.Documents.Count != 1 || document.Documents[0].RootNode is not YamlMappingNode root)
                throw new InvalidDataException("Stash config.yml must contain one YAML mapping.");
            root.Children[new YamlScalarNode("port")] = new YamlScalarNode(port.ToString(CultureInfo.InvariantCulture));
            using var writer = new StringWriter(CultureInfo.InvariantCulture);
            document.Save(writer, false);
            return writer.ToString();
        }
        catch (YamlException)
        {
            throw new InvalidDataException("Stash config.yml is invalid YAML. It was left untouched.");
        }
    }

    public async Task StartInstanceAsync(Guid instanceId, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try { await StartInstanceLockedAsync(instanceId, cancellationToken); }
        finally { _gate.Release(); }
    }

    public Task UpdateInstanceAsync(StashInstance instance, CancellationToken cancellationToken = default) =>
        UpdateInstanceLockedAsync(instance.Id, "Stash", () => stashStore.UpdateAsync(instance, cancellationToken), cancellationToken);

    public Task UpdateInstanceAsync(HydrusInstance instance, CancellationToken cancellationToken = default) =>
        UpdateInstanceLockedAsync(instance.Id, "Hydrus", () => hydrusStore.UpdateAsync(instance, cancellationToken), cancellationToken);

    public Task UpdateInstanceAsync(SwarmUIInstance instance, CancellationToken cancellationToken = default) =>
        UpdateInstanceLockedAsync(instance.Id, "SwarmUI", () => (swarmStore ?? throw new InvalidDataException("The selected backend instance no longer exists.")).UpdateAsync(instance, cancellationToken), cancellationToken);

    public Task UpdateInstanceAsync(RandomPlotInstance instance, CancellationToken cancellationToken = default) =>
        UpdateInstanceLockedAsync(instance.Id, "RandomPlotGenerator", () => (randomPlotStore ?? throw new InvalidDataException("The selected backend instance no longer exists.")).UpdateAsync(instance, cancellationToken), cancellationToken);

    public Task UpdateInstanceAsync(CwsInstance instance, CancellationToken cancellationToken = default) =>
        UpdateInstanceLockedAsync(instance.Id, "CreativeWriting", () => (cwsStore ?? throw new InvalidDataException("The selected backend instance no longer exists.")).UpdateAsync(instance, cancellationToken), cancellationToken);

    public Task UpdateInstanceAsync(ToolInstance instance, CancellationToken cancellationToken = default) =>
        UpdateInstanceLockedAsync(instance.Id, instance.Definition.Name, () => (toolStore ?? throw new InvalidDataException("The selected backend instance no longer exists.")).UpdateAsync(instance, cancellationToken), cancellationToken);

    private async Task UpdateInstanceLockedAsync(Guid instanceId, string backend, Func<Task> update, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_owned.TryGetValue(instanceId, out var process) && !process.HasExited)
                throw new InvalidDataException($"Stop {backend} before editing its configuration.");
            await update();
        }
        finally { _gate.Release(); }
    }

    private async Task StartInstanceLockedAsync(Guid instanceId, CancellationToken cancellationToken)
    {
        if (_stopping)
        {
            SetStatus(instanceId, "PSM is shutting down.");
            return;
        }
        if (_owned.TryGetValue(instanceId, out var owned))
        {
            if (!owned.HasExited) return;
            owned.Dispose();
            _owned.Remove(instanceId);
        }
        SetStatus(instanceId, "Starting");
        try
        {
            var stash = (await stashStore.GetAllAsync(cancellationToken)).FirstOrDefault(item => item.Id == instanceId);
            var hydrus = (await hydrusStore.GetAllAsync(cancellationToken)).FirstOrDefault(item => item.Id == instanceId);
            var swarm = swarmStore is null ? null
                : (await swarmStore.GetAllAsync(cancellationToken)).FirstOrDefault(item => item.Id == instanceId);
            var randomPlot = (await GetRandomPlotInstancesAsync(stash is not null || hydrus is not null || swarm is not null, cancellationToken))
                .FirstOrDefault(item => item.Id == instanceId);
            var cws = cwsStore is null ? null
                : (await cwsStore.GetAllAsync(cancellationToken)).FirstOrDefault(item => item.Id == instanceId);
            var otherFound = stash is not null || hydrus is not null || swarm is not null || randomPlot is not null || cws is not null;
            var tools = await GetToolInstancesAsync(otherFound, cancellationToken);
            var tool = tools.FirstOrDefault(item => item.Id == instanceId);
            if ((stash is null ? 0 : 1) + (hydrus is null ? 0 : 1) + (swarm is null ? 0 : 1) + (randomPlot is null ? 0 : 1) + (cws is null ? 0 : 1) + (tool is null ? 0 : 1) > 1)
                throw new InvalidDataException("The instance ID is shared by two backends.");
            string folder;
            string executable;
            Uri endpoint;
            IEnumerable<string> arguments = [];
            Dictionary<string, string> toolEnvironment = [];
            if (stash is not null && stash.IsManaged)
            {
                ValidateStashInstance(stash);
                folder = Path.GetFullPath(stash.InstallationFolder!);
                executable = Path.Combine(folder, "stash-win.exe");
                endpoint = stash.WebUiUrl;
            }
            else if (hydrus is not null && hydrus.IsManaged)
            {
                ValidateHydrusInstance(hydrus);
                folder = Path.GetFullPath(hydrus.InstallationFolder!);
                executable = Path.Combine(folder, "hydrus_client.exe");
                endpoint = hydrus.ApiEndpoint;
            }
            else if (swarm is not null && swarm.IsManaged)
            {
                ValidateSwarmUIInstance(swarm);
                folder = Path.GetFullPath(swarm.InstallationFolder!);
                executable = Path.Combine(folder, SwarmUIExecutable);
                endpoint = swarm.BaseUrl;
                arguments = ["--launch_mode", "none", "--host", swarm.ListenOnLocalNetwork ? "0.0.0.0" : "127.0.0.1", "--port", swarm.Port.ToString(CultureInfo.InvariantCulture)];
            }
            else if (randomPlot is not null && randomPlot.IsManaged)
            {
                ValidateFolder(randomPlot.InstallationFolder!, "RandomPlotGenerator.exe");
                ValidatePort(randomPlot.Port);
                folder = Path.GetFullPath(randomPlot.InstallationFolder!);
                executable = Path.Combine(folder, "RandomPlotGenerator.exe");
                endpoint = new Uri($"http://127.0.0.1:{randomPlot.Port}/");
                arguments = ["--urls", $"http://127.0.0.1:{randomPlot.Port}"];
            }
            else if (cws is not null && cws.IsManaged)
            {
                ValidateCwsInstance(cws);
                folder = Path.GetFullPath(cws.InstallationFolder!);
                executable = Path.Combine(folder, CwsInstance.ExecutableName);
                endpoint = cws.WebUiUrl;
            }
            else if (tool is not null && tool.IsManaged)
            {
                ValidateToolInstance(tool);
                folder = Path.GetFullPath(tool.InstallationFolder!);
                executable = Path.Combine(folder, tool.Definition.ExecutableName);
                endpoint = tool.BaseUrl;
                arguments = ["--urls", $"http://127.0.0.1:{tool.Port}"];
                toolEnvironment = await GetToolEnvironmentAsync(tool, tools, cancellationToken);
            }
            else
            {
                throw new InvalidDataException("No managed backend exists for this instance.");
            }
            if (randomPlot is null) await StopStaleInstanceAsync(instanceId, executable);
            EnsureLocalPortAvailable(endpoint, executable);
            cancellationToken.ThrowIfCancellationRequested();
            if (stash is not null)
                await WriteStashConfigAsync(folder, stash.Port, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            var startInfo = new ProcessStartInfo(executable) { WorkingDirectory = folder, UseShellExecute = false };
            foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);
            if (swarm is not null)
            {
                startInfo.Environment["ASPNETCORE_ENVIRONMENT"] = "Production";
                startInfo.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
            }
            if (cws is not null)
                startInfo.Environment["PSM_PATH_BASE"] = cws.PathBase;
            foreach (var (name, value) in toolEnvironment) startInfo.Environment[name] = value;
            if (randomPlot is not null)
            {
                if (randomPlot.DataFilePath is not null)
                {
                    if (!Path.IsPathFullyQualified(randomPlot.DataFilePath) || !File.Exists(randomPlot.DataFilePath))
                        throw new InvalidDataException("The existing RandomPlotGenerator data file could not be found.");
                    startInfo.ArgumentList.Add("--data-file");
                    startInfo.ArgumentList.Add(randomPlot.DataFilePath);
                }
                else
                {
                    if (randomPlotDataRoot is null) throw new InvalidDataException("RandomPlotGenerator data directory is not configured.");
                    var instanceData = Path.Combine(randomPlotDataRoot, randomPlot.Id.ToString("D"));
                    Directory.CreateDirectory(instanceData);
                    startInfo.Environment["RANDOMPLOT_DATA_DIRECTORY"] = instanceData;
                }
                startInfo.Environment["ASPNETCORE_URLS"] = $"http://127.0.0.1:{randomPlot.Port}";
                startInfo.Environment["ASPNETCORE_ENVIRONMENT"] = "Production";
                startInfo.Environment["AllowedHosts"] = "localhost;127.0.0.1;[::1]";
                startInfo.Environment["PSM_PATH_BASE"] = randomPlot.PathBase;
            }
            var process = (launchProcess is null ? Process.Start(startInfo) : launchProcess(startInfo))
                ?? throw new InvalidDataException("The backend process could not be started.");
            _owned.Add(instanceId, process);
            SetStatus(instanceId, "Running (API readiness is checked separately)", true);
        }
        catch (OperationCanceledException)
        {
            SetStatus(instanceId, "Start cancelled.");
            throw;
        }
        catch (InvalidDataException exception)
        {
            SetStatus(instanceId, exception.Message);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or Win32Exception
            or ArgumentException or InvalidOperationException or System.Security.Cryptography.CryptographicException)
        {
            SetStatus(instanceId, "Unable to start backend. Check installation, configuration and access permissions.");
            logger.LogWarning("Managed backend {InstanceId} failed to start ({ErrorType}).", instanceId, exception.GetType().Name);
        }
    }

    private async Task<Dictionary<string, string>> GetToolEnvironmentAsync(ToolInstance tool, IReadOnlyList<ToolInstance> tools,
        CancellationToken cancellationToken)
    {
        var environment = new Dictionary<string, string>
        {
            ["ASPNETCORE_ENVIRONMENT"] = "Production",
            ["PSM_PATH_BASE"] = tool.PathBase
        };
        if (tool.Kind != ToolKind.FastStash) return environment;
        if (tool.StashInstanceId is { } stashId)
        {
            var stash = (await stashStore.GetAllAsync(cancellationToken)).FirstOrDefault(item => item.Id == stashId)
                ?? throw new InvalidDataException("The linked Stash instance no longer exists. Edit FastStash and choose another one.");
            environment["PSM_STASH_URL"] = stash.WebUiUrl.AbsoluteUri;
            environment["PSM_STASH_BROWSER_URL"] = stash.BrowserUrl(stash.WebUiUrl).ToString();
        }
        if (tool.FindOcrEditor(tools) is { } editor)
            environment["PSM_OCR_EDITOR_URL"] = editor.BrowserUrl;
        else if (tool.OcrEditorId is not null)
            throw new InvalidDataException("The linked OCR Editor no longer exists. Edit FastStash and choose another one.");
        if (tool.LlmAlias is { } alias)
        {
            if (llmStore is null || toolLlmAccess is null ||
                !(await llmStore.GetAsync(cancellationToken)).Aliases.Any(item => item.Name == alias))
                throw new InvalidDataException("The linked LLM model alias no longer exists. Edit FastStash and choose another one.");
            environment["PSM_LLM_URL"] = await toolLlmAccess.GetBaseUrlAsync(cancellationToken);
            environment["PSM_LLM_MODEL"] = alias;
            environment["PSM_LLM_API_KEY"] = toolLlmAccess.Key;
        }
        return environment;
    }

    public async Task StopInstanceAsync(Guid instanceId)
    {
        await _gate.WaitAsync();
        try
        {
            await StopOwnedAsync(instanceId);
            if (_owned.ContainsKey(instanceId)) return;
            // Reclaim: stop a process launched from this instance's installation even when
            // PSM did not launch it, so Stop always works instead of reporting "no owned process".
            var executable = await FindManagedExecutableAsync(instanceId);
            if (executable is null) return;
            var stale = FindStaleProcess(executable);
            if (stale is null) return;
            using (stale)
            {
                SetStatus(instanceId, "Stopping", true);
                if (!await StopProcessTreeAsync(stale))
                {
                    SetStatus(instanceId, "Unable to confirm shutdown. The process remains running.", true);
                    return;
                }
            }
            SetStatus(instanceId, "Stopped");
        }
        finally { _gate.Release(); }
    }

    public async Task<bool> RestartInstanceAsync(Guid instanceId, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await StopOwnedAsync(instanceId);
            if (_owned.ContainsKey(instanceId)) return false;
            await StartInstanceLockedAsync(instanceId, cancellationToken);
            return true;
        }
        finally { _gate.Release(); }
    }

    public async Task RemoveInstanceAsync(string backend, Guid instanceId, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var stash = (await stashStore.GetAllAsync(cancellationToken)).Any(item => item.Id == instanceId);
            var hydrus = (await hydrusStore.GetAllAsync(cancellationToken)).Any(item => item.Id == instanceId);
            var swarm = swarmStore is not null && (await swarmStore.GetAllAsync(cancellationToken)).Any(item => item.Id == instanceId);
            var randomPlot = (await GetRandomPlotInstancesAsync(backend != "RandomPlotGenerator" && (stash || hydrus || swarm), cancellationToken))
                .Any(item => item.Id == instanceId);
            var cws = cwsStore is not null && (await cwsStore.GetAllAsync(cancellationToken)).Any(item => item.Id == instanceId);
            var tool = (await GetToolInstancesAsync(backend != "Tool", cancellationToken)).Any(item => item.Id == instanceId);
            if ((stash ? 1 : 0) + (hydrus ? 1 : 0) + (swarm ? 1 : 0) + (randomPlot ? 1 : 0) + (cws ? 1 : 0) + (tool ? 1 : 0) > 1)
                throw new InvalidDataException("The instance ID is shared by two backends.");
            if (!(backend switch { "Stash" => stash, "Hydrus" => hydrus, "SwarmUI" => swarm, "RandomPlotGenerator" => randomPlot, "CreativeWriting" => cws, "Tool" => tool, _ => false }))
                throw new InvalidDataException("The selected backend instance no longer exists.");
            await StopOwnedAsync(instanceId);
            if (_owned.ContainsKey(instanceId))
                throw new InvalidDataException(GetStatus(instanceId).Message);
            switch (backend)
            {
                case "Stash": await stashStore.RemoveAsync(instanceId, cancellationToken); break;
                case "Hydrus": await hydrusStore.RemoveAsync(instanceId, cancellationToken); break;
                case "SwarmUI": await swarmStore!.RemoveAsync(instanceId, cancellationToken); break;
                case "RandomPlotGenerator": await randomPlotStore!.RemoveAsync(instanceId, cancellationToken); break;
                case "CreativeWriting": await cwsStore!.RemoveAsync(instanceId, cancellationToken); break;
                case "Tool": await toolStore!.RemoveAsync(instanceId, cancellationToken); break;
            }
        }
        finally { _gate.Release(); }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            var stash = await stashStore.GetAllAsync(stoppingToken);
            var hydrus = await hydrusStore.GetAllAsync(stoppingToken);
            var swarm = await GetSwarmUIInstancesForAutostartAsync(stoppingToken);
            var randomPlot = await GetRandomPlotInstancesForAutostartAsync(stoppingToken);
            var cws = await GetCwsInstancesForAutostartAsync(stoppingToken);
            var tools = await GetToolInstancesAsync(true, stoppingToken);
            foreach (var id in stash.Where(item => item.IsManaged && item.StartWithApp).Select(item => item.Id)
                .Concat(hydrus.Where(item => item.IsManaged && item.StartWithApp).Select(item => item.Id))
                .Concat(swarm.Where(item => item.IsManaged && item.StartWithApp).Select(item => item.Id))
                .Concat(randomPlot.Where(item => item.IsManaged && item.StartWithApp).Select(item => item.Id))
                .Concat(cws.Where(item => item.IsManaged && item.StartWithApp).Select(item => item.Id))
                .Concat(tools.Where(item => item.IsManaged && item.StartWithApp).Select(item => item.Id)).Distinct())
                await StartInstanceAsync(id, stoppingToken);
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                await _gate.WaitAsync(stoppingToken);
                try
                {
                    foreach (var entry in _owned.ToArray())
                    {
                        if (!entry.Value.HasExited) continue;
                        SetStatus(entry.Key, $"Exited (code {entry.Value.ExitCode}).");
                        entry.Value.Dispose();
                        _owned.Remove(entry.Key);
                    }
                }
                finally { _gate.Release(); }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        catch (Exception exception)
        {
            logger.LogWarning("Managed backend monitoring could not continue ({ErrorType}).", exception.GetType().Name);
        }
        finally
        {
            await _gate.WaitAsync();
            try
            {
                _stopping = true;
                foreach (var id in _owned.Keys.ToArray()) await StopOwnedAsync(id);
            }
            finally { _gate.Release(); }
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(CancellationToken.None);
        try
        {
            _stopping = true;
            foreach (var id in _owned.Keys.ToArray()) await StopOwnedAsync(id);
        }
        finally { _gate.Release(); }
        await base.StopAsync(cancellationToken);
    }

    private async Task StopOwnedAsync(Guid instanceId)
    {
        if (!_owned.TryGetValue(instanceId, out var process))
        {
            SetStatus(instanceId, "Stopped (no PSM-owned process)");
            return;
        }
        try
        {
            if (!process.HasExited)
            {
                SetStatus(instanceId, "Stopping", true);
                if (!await StopProcessTreeAsync(process))
                    throw new InvalidOperationException("The owned process did not exit within the shutdown deadline.");
            }
            _owned.Remove(instanceId);
            process.Dispose();
            SetStatus(instanceId, "Stopped");
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException or OperationCanceledException)
        {
            SetStatus(instanceId, "Unable to confirm shutdown. The owned process remains tracked.", true);
            logger.LogWarning("Managed backend {InstanceId} shutdown failed ({ErrorType}).", instanceId, exception.GetType().Name);
        }
    }

    private static async Task<bool> StopProcessTreeAsync(Process process)
    {
        try { process.CloseMainWindow(); }
        catch (Win32Exception) { }
        using var gracefulTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            await process.WaitForExitAsync(gracefulTimeout.Token);
            return true;
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException) { return false; }
            using var killTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try { await process.WaitForExitAsync(killTimeout.Token); }
            catch (OperationCanceledException) { }
            return process.HasExited;
        }
    }

    private void SetStatus(Guid id, string message, bool running = false) => _statuses[id] = new(message, running);

    private async Task<IReadOnlyList<RandomPlotInstance>> GetRandomPlotInstancesAsync(bool allowUnavailable, CancellationToken cancellationToken)
    {
        if (randomPlotStore is null) return [];
        try { return await randomPlotStore.GetAllAsync(cancellationToken); }
        catch (Exception exception) when (allowUnavailable && exception is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("RandomPlotGenerator configuration unavailable while managing another backend ({ErrorType}).", exception.GetType().Name);
            return [];
        }
    }

    private async Task<IReadOnlyList<SwarmUIInstance>> GetSwarmUIInstancesForAutostartAsync(CancellationToken cancellationToken)
    {
        if (swarmStore is null) return [];
        try { return await swarmStore.GetAllAsync(cancellationToken); }
        catch (Exception exception) when (exception is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("SwarmUI autostart skipped ({ErrorType}).", exception.GetType().Name);
            return [];
        }
    }

    private async Task<IReadOnlyList<RandomPlotInstance>> GetRandomPlotInstancesForAutostartAsync(CancellationToken cancellationToken)
    {
        if (randomPlotStore is null) return [];
        try { return await randomPlotStore.GetAllAsync(cancellationToken); }
        catch (Exception exception) when (exception is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("RandomPlotGenerator autostart skipped ({ErrorType}).", exception.GetType().Name);
            return [];
        }
    }

    private async Task<IReadOnlyList<CwsInstance>> GetCwsInstancesForAutostartAsync(CancellationToken cancellationToken)
    {
        if (cwsStore is null) return [];
        try { return await cwsStore.GetAllAsync(cancellationToken); }
        catch (Exception exception) when (exception is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("Creative Writing Snippets autostart skipped ({ErrorType}).", exception.GetType().Name);
            return [];
        }
    }

    private async Task<IReadOnlyList<ToolInstance>> GetToolInstancesAsync(bool allowUnavailable, CancellationToken cancellationToken)
    {
        if (toolStore is null) return [];
        try { return await toolStore.GetAllAsync(cancellationToken); }
        catch (Exception exception) when (allowUnavailable && exception is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("Tool configuration unavailable ({ErrorType}).", exception.GetType().Name);
            return [];
        }
    }

    private static void ValidatePort(int port)
    {
        if (port is < 1 or > 65535) throw new InvalidDataException("Port must be between 1 and 65535.");
    }

    private static void ValidateFolder(string folder, string executable)
    {
        if (!Path.IsPathFullyQualified(folder) || !Directory.Exists(folder) || !File.Exists(Path.Combine(folder, executable)))
            throw new InvalidDataException($"Installation folder must be absolute and contain {executable}.");
    }

    private async Task StopStaleInstanceAsync(Guid instanceId, string executable)
    {
        var stale = FindStaleProcess(executable);
        if (stale is null) return;
        using (stale)
        {
            SetStatus(instanceId, "Stopping the previous instance from this installation...", true);
            if (!await StopProcessTreeAsync(stale))
                throw new InvalidDataException("The previous process from this installation did not exit. Stop it manually and try again.");
        }
    }

    private static Process? FindStaleProcess(string executable)
    {
        foreach (var candidate in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(executable)))
        {
            try
            {
                if (candidate.HasExited) { candidate.Dispose(); continue; }
                var path = candidate.MainModule?.FileName;
                if (path is not null && string.Equals(path, executable, StringComparison.OrdinalIgnoreCase))
                    return candidate;
                candidate.Dispose();
            }
            catch (Win32Exception) { candidate.Dispose(); }
            catch (InvalidOperationException) { candidate.Dispose(); }
        }
        return null;
    }

    private async Task<string?> FindManagedExecutableAsync(Guid instanceId, CancellationToken cancellationToken = default)
    {
        var stash = (await stashStore.GetAllAsync(cancellationToken)).FirstOrDefault(item => item.Id == instanceId);
        if (stash is { IsManaged: true })
            return Path.Combine(Path.GetFullPath(stash.InstallationFolder!), "stash-win.exe");
        var hydrus = (await hydrusStore.GetAllAsync(cancellationToken)).FirstOrDefault(item => item.Id == instanceId);
        if (hydrus is { IsManaged: true })
            return Path.Combine(Path.GetFullPath(hydrus.InstallationFolder!), "hydrus_client.exe");
        if (swarmStore is not null)
        {
            var swarm = (await swarmStore.GetAllAsync(cancellationToken)).FirstOrDefault(item => item.Id == instanceId);
            if (swarm is { IsManaged: true })
                return Path.Combine(Path.GetFullPath(swarm.InstallationFolder!), SwarmUIExecutable);
        }
        if (cwsStore is not null)
        {
            var cws = (await cwsStore.GetAllAsync(cancellationToken)).FirstOrDefault(item => item.Id == instanceId);
            if (cws is { IsManaged: true })
                return Path.Combine(Path.GetFullPath(cws.InstallationFolder!), CwsInstance.ExecutableName);
        }
        if ((await GetToolInstancesAsync(true, cancellationToken)).FirstOrDefault(item => item.Id == instanceId) is { IsManaged: true } tool)
            return Path.Combine(Path.GetFullPath(tool.InstallationFolder!), tool.Definition.ExecutableName);
        // RandomPlotGenerator instances may share one published folder, so a process
        // match by executable path cannot identify a single instance to reclaim.
        return null;
    }

    private static void EnsureLocalPortAvailable(Uri endpoint, string? executable = null)
    {
        if (!endpoint.IsLoopback) return;
        var address = endpoint.Host == "[::1]" ? IPAddress.IPv6Loopback : IPAddress.Loopback;
        var listener = new TcpListener(address, endpoint.Port) { ExclusiveAddressUse = true };
        try { listener.Start(); }
        catch (SocketException)
        {
            var sameNameRunning = executable is not null &&
                Process.GetProcessesByName(Path.GetFileNameWithoutExtension(executable)).Length > 0;
            throw new InvalidDataException(sameNameRunning
                ? "The API port is already in use and a process with the same name is running; stop it or free the port, then start again."
                : "The API port is already in use. PSM will not take ownership.");
        }
        finally { listener.Stop(); }
    }

    private static async Task WriteStashConfigAsync(string folder, int port, CancellationToken cancellationToken)
    {
        var path = Path.Combine(folder, "config.yml");
        var yaml = File.Exists(path) ? await File.ReadAllTextAsync(path, cancellationToken) : string.Empty;
        var updated = UpdateStashConfigPort(yaml, port);
        var temporary = Path.Combine(folder, $"config.yml.{Guid.NewGuid():N}.tmp");
        try
        {
            await File.WriteAllTextAsync(temporary, updated, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, path, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}