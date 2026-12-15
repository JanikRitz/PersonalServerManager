using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace PersonalServerManager.Llm;

public sealed record ManagedLlmStatus(string Message, bool IsRunning = false);
public sealed record LlmObservation(bool IsReady, string Message);

public sealed class ManagedLlmService(
    ILlmConfigurationStore store,
    ILogger<ManagedLlmService> logger,
    Func<ProcessStartInfo, Process?>? launch = null) : BackgroundService, ILlmInstanceLifecycle
{
    public bool IsRunning(Guid id) => GetStatus(id).IsRunning;

    private static readonly HttpClient ProbeClient = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        ConnectTimeout = TimeSpan.FromSeconds(3)
    })
    { Timeout = Timeout.InfiniteTimeSpan };
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _sync = new();
    private readonly Dictionary<Guid, OwnedProcess> _owned = [];
    private readonly Dictionary<Guid, ManagedLlmStatus> _statuses = [];
    private bool _shutdown;

    public ManagedLlmStatus GetStatus(Guid id)
    {
        lock (_sync)
        {
            RefreshExited(id);
            return _statuses.GetValueOrDefault(id) ?? new("Stopped");
        }
    }

    public async Task<LlmObservation> ObserveAsync(LlmInstance instance, CancellationToken cancellationToken = default)
    {
        if (instance.IsManaged && !GetStatus(instance.Id).IsRunning)
            return new(false, "Stopped; inference was not probed.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            var root = instance.BaseUrl.TrimEnd('/');
            var health = instance.Provider is LlmProvider.LlamaCpp or LlmProvider.Strata;
            var endpoint = health
                ? (root.EndsWith("/v1", StringComparison.Ordinal) ? root[..^3] : root) + "/health"
                : root + "/models";
            using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
            if (!string.IsNullOrEmpty(instance.ApiKey))
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", instance.ApiKey);
            using var response = await ProbeClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (!response.IsSuccessStatusCode)
                return new(false, $"Inference unavailable (HTTP {(int)response.StatusCode}); it may still be loading.");
            await response.Content.LoadIntoBufferAsync(1024 * 1024, timeout.Token);
            using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(timeout.Token));
            var ready = health
                ? json.RootElement.TryGetProperty("status", out var status) && status.GetString() is "ok" or "ready" &&
                    (instance.Provider != LlmProvider.Strata ||
                        json.RootElement.TryGetProperty("loaded", out var loaded) && loaded.ValueKind == JsonValueKind.True)
                : json.RootElement.TryGetProperty("data", out var models) &&
                    models.ValueKind == JsonValueKind.Array && models.GetArrayLength() > 0;
            return ready ? new(true, "Ready") : new(false, "Inference is loading or no model is available.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new(false, "Inference readiness probe timed out.");
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or JsonException or
            InvalidOperationException or ArgumentException)
        {
            return new(false, "Inference readiness could not be confirmed. Check the endpoint and credentials.");
        }
    }

    public async Task StartAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try { await StartCoreAsync(id, cancellationToken); }
        finally { _gate.Release(); }
    }

    private async Task StartCoreAsync(Guid id, CancellationToken cancellationToken)
    {
        if (_shutdown) throw new InvalidOperationException("The LLM manager is shutting down.");
        lock (_sync)
        {
            RefreshExited(id);
            if (_owned.ContainsKey(id)) return;
        }
        try
        {
            var config = await store.GetAsync(cancellationToken);
            var instance = config.Instances.SingleOrDefault(item => item.Id == id)
                ?? throw new InvalidOperationException("The LLM instance no longer exists.");
            if (instance.Launch is not { } settings)
                throw new InvalidOperationException("External LLM servers cannot be started or adopted.");
            var info = BuildStartInfo(instance);
            lock (_sync)
            {
                foreach (var other in _owned.Keys.ToArray()) RefreshExited(other);
                var conflict = _owned.Values.FirstOrDefault(other => instance.GpuGroup is not null &&
                    string.Equals(other.Instance.GpuGroup, instance.GpuGroup, StringComparison.OrdinalIgnoreCase));
                if (conflict is not null)
                    throw new InvalidOperationException($"GPU group is reserved by '{conflict.Instance.Name}'. Stop that instance first.");
            }
            CheckPort(settings.Port);
            cancellationToken.ThrowIfCancellationRequested();
            var job = OperatingSystem.IsWindows() ? new ProcessJob() : null;
            Process? process = null;
            try
            {
                if (launch is null && job is not null)
                    process = job.Start(info);
                else
                {
                    process = (launch ?? Process.Start)(info)
                        ?? throw new InvalidOperationException("The LLM process could not be started.");
                    job?.Assign(process);
                }
                lock (_sync)
                {
                    _owned.Add(id, new(instance, process, job));
                    _statuses[id] = new("Running (inference readiness is checked separately).", true);
                }
            }
            catch
            {
                if (process is not null)
                {
                    // Retain ownership if cleanup fails; in particular, never free its GPU group early.
                    lock (_sync) _owned[id] = new(instance, process, job);
                    await StopCoreAsync(id);
                }
                else job?.Dispose();
                throw;
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception exception) when (IsExpected(exception))
        {
            lock (_sync)
                _statuses[id] = new($"Could not start: {SafeMessage(exception)}", _owned.ContainsKey(id));
            logger.LogWarning("Managed LLM {InstanceId} failed to start; check its configuration and resource conflicts.", id);
            throw;
        }
    }

    public async Task StopInstanceAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try { await StopCoreAsync(id); }
        finally { _gate.Release(); }
    }

    public async Task SaveInstanceAsync(LlmInstance instance, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            EnsureStopped(instance.Id, "editing");
            if (_shutdown) throw new InvalidOperationException("The LLM manager is shutting down.");
            await store.UpdateAsync(config => config with
            {
                Instances = config.Instances.Where(item => item.Id != instance.Id).Append(instance).ToArray()
            }, cancellationToken);
        }
        finally { _gate.Release(); }
    }

    public async Task SaveInstanceAsync(LlmInstance instance, IReadOnlyList<LlmModelAlias> aliases,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(aliases);
        if (aliases.Any(alias => alias.InstanceId != instance.Id))
            throw new InvalidDataException("Each alias in this edit must target the edited LLM instance.");
        await _gate.WaitAsync(cancellationToken);
        try
        {
            EnsureStopped(instance.Id, "editing");
            if (_shutdown) throw new InvalidOperationException("The LLM manager is shutting down.");
            await store.UpdateAsync(config => config with
            {
                Instances = config.Instances.Where(item => item.Id != instance.Id).Append(instance).ToArray(),
                Aliases = config.Aliases.Where(alias => alias.InstanceId != instance.Id).Concat(aliases).ToArray()
            }, cancellationToken);
        }
        finally { _gate.Release(); }
    }

    public async Task RemoveInstanceAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            EnsureStopped(id, "removing");
            await store.UpdateAsync(config =>
            {
                return config with
                {
                    Instances = config.Instances.Where(item => item.Id != id).ToArray(),
                    Aliases = config.Aliases.Where(alias => alias.InstanceId != id).ToArray(),
                    // Preserve a stale cover selection so callers report it rather than silently switching.
                    CoverAlias = config.CoverAlias
                };
            }, cancellationToken);
            lock (_sync) _statuses.Remove(id);
        }
        finally { _gate.Release(); }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await _gate.WaitAsync(stoppingToken);
            try
            {
                var config = await store.GetAsync(stoppingToken);
                foreach (var instance in config.Instances.Where(item => item.Launch?.StartWithApp == true)
                    .OrderBy(item => item.Id))
                {
                    try { await StartCoreAsync(instance.Id, stoppingToken); }
                    catch (Exception exception) when (IsExpected(exception)) { }
                }
            }
            finally { _gate.Release(); }
            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
                await _gate.WaitAsync(stoppingToken);
                try
                {
                    Guid[] wrappers;
                    lock (_sync)
                    {
                        foreach (var id in _owned.Keys.ToArray()) RefreshExited(id);
                        wrappers = _owned.Where(item => item.Value.Process.HasExited).Select(item => item.Key).ToArray();
                    }
                    foreach (var id in wrappers)
                    {
                        try
                        {
                            await StopCoreAsync(id);
                            lock (_sync) _statuses[id] = new("Exited; remaining owned children were stopped.");
                        }
                        catch (Exception exception) when (IsExpected(exception)) { }
                    }
                }
                finally { _gate.Release(); }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        catch (Exception exception) when (IsExpected(exception))
        {
            logger.LogWarning("Managed LLM startup/monitoring could not read configuration. Check the LLM inventory.");
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(CancellationToken.None);
        try
        {
            _shutdown = true;
            Guid[] ids;
            lock (_sync) ids = _owned.Keys.ToArray();
            foreach (var id in ids)
            {
                try { await StopCoreAsync(id); }
                catch (Exception exception) when (IsExpected(exception)) { }
            }
        }
        finally { _gate.Release(); }
        await base.StopAsync(cancellationToken);
    }

    private async Task StopCoreAsync(Guid id)
    {
        OwnedProcess? owned;
        lock (_sync) _owned.TryGetValue(id, out owned);
        if (owned is null) { lock (_sync) _statuses[id] = new("Stopped"); return; }
        try
        {
            if (!owned.Process.HasExited)
            {
                try { owned.Process.CloseMainWindow(); }
                catch (Win32Exception) { }
                await WaitForShutdownAsync(owned, TimeSpan.FromSeconds(2));
            }
            if (IsAlive(owned))
            {
                owned.Job?.Terminate();
                if (!owned.Process.HasExited) owned.Process.Kill(entireProcessTree: true);
                await WaitForShutdownAsync(owned, TimeSpan.FromSeconds(5));
            }
            if (IsAlive(owned)) throw new InvalidOperationException("Owned processes did not exit within the shutdown deadline.");
            lock (_sync)
            {
                _owned.Remove(id);
                _statuses[id] = new("Stopped");
                owned.Dispose();
            }
        }
        catch (Exception exception) when (IsExpected(exception))
        {
            lock (_sync) _statuses[id] = new("Could not confirm shutdown. GPU reservation retained; retry stopping.", true);
            logger.LogWarning("Managed LLM {InstanceId} shutdown was not confirmed; ownership and GPU reservation retained.", id);
            throw;
        }
    }

    private static async Task WaitForShutdownAsync(OwnedProcess owned, TimeSpan duration)
    {
        var deadline = Stopwatch.StartNew();
        while (IsAlive(owned) && deadline.Elapsed < duration) await Task.Delay(50);
    }

    private static bool IsAlive(OwnedProcess owned) =>
        !owned.Process.HasExited || owned.Job?.HasProcesses == true;

    private void RefreshExited(Guid id)
    {
        if (!_owned.TryGetValue(id, out var owned)) return;
        if (IsAlive(owned))
        {
            if (owned.Process.HasExited) _statuses[id] = new("Foreground process exited; owned children still active. Stop to clean up.", true);
            return;
        }
        _owned.Remove(id);
        _statuses[id] = new("Exited.");
        owned.Dispose();
    }

    private void EnsureStopped(Guid id, string operation)
    {
        lock (_sync)
        {
            RefreshExited(id);
            if (_owned.ContainsKey(id))
                throw new InvalidOperationException($"Stop the managed LLM before {operation} its configuration.");
        }
    }

    private static ProcessStartInfo BuildStartInfo(LlmInstance instance)
    {
        var settings = instance.Launch!;
        RequireFile(settings.ExecutablePath, "The native executable");
        if (OperatingSystem.IsWindows() && Path.GetExtension(settings.ExecutablePath).ToLowerInvariant() is not (".exe" or ".com"))
            throw new InvalidDataException("Choose a native .exe or .com executable, not a script or shell launcher.");
        if (settings.WorkingDirectory.Length > 0 &&
            (!Path.IsPathFullyQualified(settings.WorkingDirectory) || !Directory.Exists(settings.WorkingDirectory)))
            throw new InvalidDataException("The working directory must be an existing absolute directory.");
        if (settings.Port is < 1 or > 65535) throw new InvalidDataException("Choose a valid TCP port.");
        var info = new ProcessStartInfo(settings.ExecutablePath)
        {
            WorkingDirectory = settings.WorkingDirectory.Length == 0
                ? Path.GetDirectoryName(settings.ExecutablePath)! : settings.WorkingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = false
        };
        if (settings.LegacyArguments is not null)
        {
            info.Arguments = settings.LegacyArguments;
            return info;
        }
        if (instance.BaseUrl.TrimEnd('/') != $"http://127.0.0.1:{settings.Port}/v1")
            throw new InvalidDataException("Managed inference must use its configured loopback address and port.");
        void Add(params string[] args)
        {
            foreach (var arg in args) info.ArgumentList.Add(arg);
        }
        if (instance.Provider == LlmProvider.LlamaCpp)
        {
            RequireFile(settings.ModelPath, "The GGUF model");
            if (string.IsNullOrWhiteSpace(settings.ModelId) || settings.ModelId.Any(char.IsControl) ||
                settings.ContextSize < 1 || settings.Parallel < 1 ||
                settings.GpuLayers != "all" && (!int.TryParse(settings.GpuLayers, out var layers) || layers < 0) ||
                settings.CacheType is not ("f32" or "f16" or "bf16" or "q8_0" or "q4_0" or "q4_1" or "iq4_nl" or "q5_0" or "q5_1"))
                throw new InvalidDataException("Check the model ID, context, parallel slots, GPU layers, and cache type.");
            Add("--host", "127.0.0.1", "--port", settings.Port.ToString(CultureInfo.InvariantCulture),
                "--model", settings.ModelPath, "--alias", settings.ModelId,
                "--ctx-size", settings.ContextSize.ToString(CultureInfo.InvariantCulture),
                "--n-gpu-layers", settings.GpuLayers,
                "--cache-type-k", settings.CacheType, "--cache-type-v", settings.CacheType,
                "--parallel", settings.Parallel.ToString(CultureInfo.InvariantCulture));
            if (!string.IsNullOrWhiteSpace(settings.ProjectorPath))
            {
                RequireFile(settings.ProjectorPath, "The multimodal projector");
                Add("--mmproj", settings.ProjectorPath);
            }
        }
        else if (instance.Provider == LlmProvider.Strata)
        {
            RequireFile(settings.StrataScriptPath, "The Strata terminal script");
            RequireFile(settings.StrataConfigPath, "The Strata run configuration");
            if (!string.Equals(Path.GetFileName(settings.StrataScriptPath), "strata.py", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Choose the installed terminal\\strata.py entrypoint.");
            if (!string.IsNullOrEmpty(settings.StrataComponentsDirectory) &&
                (!Path.IsPathFullyQualified(settings.StrataComponentsDirectory) ||
                    settings.StrataComponentsDirectory.Any(char.IsControl) ||
                    !Directory.Exists(settings.StrataComponentsDirectory)))
                throw new InvalidDataException("The Strata components directory must be an existing absolute directory.");
            var state = Path.Combine(info.WorkingDirectory, ".psm-strata", instance.Id.ToString("N"));
            Directory.CreateDirectory(state);
            var profile = PrepareStrataProfile(settings.StrataConfigPath, state);
            Add(settings.StrataScriptPath, "serve", "--profile", profile,
                "--host", "127.0.0.1", "--port", settings.Port.ToString(CultureInfo.InvariantCulture),
                "--shutdown-timeout", "2", "--offline");
            info.Environment["STRATA_KEEP_LEFTOVERS"] = "1";
            info.Environment["STRATA_DATA_DIR"] = state;
            info.Environment["STRATA_COMPONENTS_DIR"] = string.IsNullOrEmpty(settings.StrataComponentsDirectory)
                ? Path.Combine(state, "components") : settings.StrataComponentsDirectory;
            info.Environment["STRATA_SETTINGS_FILE"] = Path.Combine(state, "settings.json");
            info.Environment["STRATA_INSTALL_DIR"] = Path.Combine(state, "install");
            info.Environment["STRATA_PROFILE_DIR"] = Path.Combine(state, "profiles");
            info.Environment["STRATA_RUNTIME_DIR"] = Path.Combine(state, "runtime");
            info.Environment["STRATA_NO_PATH"] = "1";
            info.Environment["PYTHONUTF8"] = "1";
            info.Environment["APPDATA"] = Directory.CreateDirectory(Path.Combine(state, "roaming")).FullName;
            info.Environment["LOCALAPPDATA"] = Directory.CreateDirectory(Path.Combine(state, "local")).FullName;
            info.Environment["XDG_STATE_HOME"] = state;
            var temporary = Directory.CreateDirectory(Path.Combine(state, "tmp")).FullName;
            info.Environment["TEMP"] = temporary;
            info.Environment["TMP"] = temporary;
            info.Environment["TMPDIR"] = temporary;
            // A key is opt-in through this instance or its explicit profile, never inherited from the manager.
            info.Environment.Remove("STRATA_API_KEY");
            if (!string.IsNullOrEmpty(instance.ApiKey)) info.Environment["STRATA_API_KEY"] = instance.ApiKey;
        }
        else throw new InvalidDataException("Generic managed servers require migrated legacy arguments.");
        return info;
    }

    private static string PrepareStrataProfile(string original, string state)
    {
        using var stream = File.OpenRead(original);
        if (stream.Length > 4 * 1024 * 1024)
            throw new InvalidDataException("The Strata run configuration is too large.");
        var config = JsonNode.Parse(stream) as JsonObject
            ?? throw new InvalidDataException("The Strata run configuration must be a JSON object.");
        config["log"] = Path.Combine(state, "engine.log");
        var profile = Path.Combine(state, "runconfig.json");
        var pending = profile + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(pending, config.ToJsonString());
            File.Move(pending, profile, true);
        }
        finally { if (File.Exists(pending)) File.Delete(pending); }
        return profile;
    }

    private static void RequireFile(string path, string description)
    {
        if (!Path.IsPathFullyQualified(path) || path.Any(char.IsControl) || !File.Exists(path))
            throw new InvalidDataException($"{description} must be an existing absolute file path.");
    }

    private static void CheckPort(int port)
    {
        try
        {
            using var socket = new Socket(AddressFamily.InterNetworkV6, SocketType.Stream, ProtocolType.Tcp);
            socket.DualMode = true;
            socket.ExclusiveAddressUse = true;
            socket.Bind(new IPEndPoint(IPAddress.IPv6Any, port));
        }
        catch (SocketException)
        {
            throw new InvalidOperationException("The configured port is occupied. No listener was adopted or stopped.");
        }
    }

    private static bool IsExpected(Exception exception) => exception is InvalidDataException or IOException or ArgumentException or
        InvalidOperationException or Win32Exception or UnauthorizedAccessException or System.Text.Json.JsonException;

    private static string SafeMessage(Exception exception) => exception is InvalidDataException or InvalidOperationException
        ? exception.Message : "Check the configured paths, permissions, and native executable.";

    private sealed record OwnedProcess(LlmInstance Instance, Process Process, ProcessJob? Job) : IDisposable
    {
        public void Dispose() { Job?.Dispose(); Process.Dispose(); }
    }

    private sealed class ProcessJob : IDisposable
    {
        private readonly SafeFileHandle _handle;

        public ProcessJob()
        {
            _handle = CreateJobObjectW(IntPtr.Zero, null);
            if (_handle.IsInvalid) throw new Win32Exception();
        }

        public void Assign(Process process)
        {
            if (!AssignProcessToJobObject(_handle, process.Handle))
            {
                if (process.HasExited) return;
                throw new Win32Exception();
            }
        }

        public Process Start(ProcessStartInfo info)
        {
            var arguments = info.ArgumentList.Count > 0
                ? string.Join(" ", info.ArgumentList.Select(QuoteArgument)) : info.Arguments;
            var command = new StringBuilder(QuoteArgument(info.FileName) + " " + arguments);
            var environment = Marshal.StringToHGlobalUni(string.Join('\0', info.Environment
                .OrderBy(item => item.Key, StringComparer.OrdinalIgnoreCase)
                .Select(item => $"{item.Key}={item.Value}")) + "\0\0");
            try
            {
                var startup = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>() };
                // Suspend before any user code runs so even immediately-spawned engines belong to our job.
                if (!CreateProcessW(info.FileName, command, IntPtr.Zero, IntPtr.Zero, false,
                    0x08000000 | 0x00000400 | 0x00000004, environment, info.WorkingDirectory,
                    ref startup, out var native))
                    throw new Win32Exception();
                try
                {
                    if (!AssignProcessToJobObject(_handle, native.Process)) throw new Win32Exception();
                    var process = Process.GetProcessById((int)native.ProcessId);
                    try
                    {
                        if (ResumeThread(native.Thread) == uint.MaxValue) throw new Win32Exception();
                        return process;
                    }
                    catch { process.Dispose(); throw; }
                }
                catch
                {
                    TerminateProcess(native.Process, 1);
                    WaitForSingleObject(native.Process, 5000);
                    throw;
                }
                finally
                {
                    CloseHandle(native.Thread);
                    CloseHandle(native.Process);
                }
            }
            finally { Marshal.FreeHGlobal(environment); }
        }

        private static string QuoteArgument(string value)
        {
            var result = new StringBuilder("\"");
            var slashes = 0;
            foreach (var character in value)
            {
                if (character == '\\') { slashes++; continue; }
                result.Append('\\', character == '"' ? slashes * 2 + 1 : slashes);
                result.Append(character);
                slashes = 0;
            }
            return result.Append('\\', slashes * 2).Append('"').ToString();
        }

        public bool HasProcesses
        {
            get
            {
                if (!QueryInformationJobObject(_handle, 1, out var info, Marshal.SizeOf<JobAccounting>(), IntPtr.Zero))
                    throw new Win32Exception();
                return info.ActiveProcesses > 0;
            }
        }

        public void Terminate()
        {
            if (!TerminateJobObject(_handle, 1)) throw new Win32Exception();
        }

        public void Dispose() => _handle.Dispose();

        [StructLayout(LayoutKind.Sequential)]
        private struct JobAccounting
        {
            public long TotalUserTime, TotalKernelTime, ThisPeriodTotalUserTime, ThisPeriodTotalKernelTime;
            public uint TotalPageFaultCount, TotalProcesses, ActiveProcesses, TotalTerminatedProcesses;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct StartupInfo
        {
            public int Size;
            public IntPtr Reserved, Desktop, Title;
            public uint X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute, Flags;
            public ushort ShowWindow, ReservedSize;
            public IntPtr ReservedBytes, StandardInput, StandardOutput, StandardError;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ProcessInformation
        {
            public IntPtr Process, Thread;
            public uint ProcessId, ThreadId;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CreateProcessW(string application, StringBuilder command, IntPtr processAttributes,
            IntPtr threadAttributes, [MarshalAs(UnmanagedType.Bool)] bool inheritHandles, uint flags,
            IntPtr environment, string directory, ref StartupInfo startup, out ProcessInformation process);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint ResumeThread(IntPtr thread);
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool TerminateProcess(IntPtr process, uint code);
        [DllImport("kernel32.dll")]
        private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);
        [DllImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr handle);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateJobObjectW(IntPtr attributes, string? name);
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool AssignProcessToJobObject(SafeFileHandle job, IntPtr process);
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool QueryInformationJobObject(SafeFileHandle job, int informationClass,
            out JobAccounting information, int length, IntPtr returnLength);
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool TerminateJobObject(SafeFileHandle job, uint exitCode);
    }
}
