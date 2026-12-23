using System.Text.Json;
using Haa.Core.Config;
using Haa.Core.Emulator;
using Haa.Core.Interface;
using Haa.Core.Maa;
using Haa.Core.Runner;
using Haa.Core.Update;
using Haa.Wpf.Infrastructure;
using Haa.Wpf.ViewModels;

namespace Haa.Wpf.Tests;

public static class ConnectionOptionsUnificationTests
{
    private sealed class RecordingConnectOptionsBuilder : IMaaConnectOptionsBuilder
    {
        private readonly MaaConnectOptionsBuilder _inner;

        public RecordingConnectOptionsBuilder(MaaConnectOptionsBuilder inner)
        {
            _inner = inner;
        }

        public List<DeviceConnectionSnapshot> Snapshots { get; } = [];
        public int DetailedCallCount { get; private set; }

        public Task<MaaConnectOptions> BuildAsync(
            DeviceConnectionSnapshot snapshot,
            bool ensureTcpConnected = true,
            CancellationToken ct = default)
            => _inner.BuildAsync(snapshot, ensureTcpConnected, ct);

        public async Task<MaaConnectBuildResult> BuildDetailedAsync(
            DeviceConnectionSnapshot snapshot,
            bool ensureTcpConnected = true,
            CancellationToken ct = default)
        {
            DetailedCallCount++;
            Snapshots.Add(snapshot);
            return await _inner.BuildDetailedAsync(snapshot, ensureTcpConnected, ct).ConfigureAwait(false);
        }
    }

    public static void Register(TestRunner runner, string repoRoot, InterfaceDocument interfaceDoc)
    {
        runner.Add("ConnectionVm.PresetSwitchAndExtraToggles_EnforceMutualExclusivity", () =>
        {
            var tempDir = Path.Combine(Path.GetTempPath(), $"haa-conn-excl-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            try
            {
                var configStore = new ConfigStore(tempDir, interfaceDoc, TimeSpan.FromMilliseconds(20));
                var discovery = new EmulatorDiscovery(new FakeEmulatorEnv());
                var session = new FakeSession();
                var vm = new ConnectionViewModel(
                    configStore,
                    interfaceDoc,
                    discovery,
                    new FakeRuntimeFactory(session),
                    new ImmediateDispatcher(),
                    new FakeDialogService());

                // Switching PresetName from LDPlayer to MuMu 12 disables LdExtrasEnabled and enables MumuExtrasEnabled
                vm.PresetName = "雷电模拟器";
                Assert.True(vm.LdExtrasEnabled);
                Assert.False(vm.MumuExtrasEnabled);
                Assert.False(vm.AvdExtrasEnabled);
                Assert.False(vm.ModAvdExtrasEnabled);
                Assert.False(vm.AndrowsExtrasEnabled);

                vm.PresetName = "MuMu 模拟器 12";
                Assert.False(vm.LdExtrasEnabled);
                Assert.True(vm.MumuExtrasEnabled);
                Assert.False(vm.AvdExtrasEnabled);
                Assert.False(vm.ModAvdExtrasEnabled);
                Assert.False(vm.AndrowsExtrasEnabled);

                // Switching PresetName to BlueStacks, Nox, or WSA disables all five emulator extra flags
                vm.PresetName = "蓝叠模拟器 (BlueStacks)";
                AssertAllExtrasDisabled(vm);

                vm.MumuExtrasEnabled = true;
                vm.PresetName = "夜神模拟器";
                AssertAllExtrasDisabled(vm);

                vm.AndrowsExtrasEnabled = true;
                vm.PresetName = "WSA / 通用 ADB";
                AssertAllExtrasDisabled(vm);

                // Enabling any single extra toggle disables the other four
                vm.LdExtrasEnabled = true;
                AssertSingleExtraEnabled(vm, ld: true);

                vm.MumuExtrasEnabled = true;
                AssertSingleExtraEnabled(vm, mumu: true);

                vm.AvdExtrasEnabled = true;
                AssertSingleExtraEnabled(vm, avd: true);

                vm.ModAvdExtrasEnabled = true;
                AssertSingleExtraEnabled(vm, modAvd: true);

                vm.AndrowsExtrasEnabled = true;
                AssertSingleExtraEnabled(vm, androws: true);
            }
            finally
            {
                try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
            }
        });

        runner.AddAsync("ConnectionVm.TestConnectionAndBenchmark_UseConnectOptionsBuilderWithFullOptions", async () =>
        {
            var tempDir = Path.Combine(Path.GetTempPath(), $"haa-conn-builder-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            try
            {
                var configStore = new ConfigStore(tempDir, interfaceDoc, TimeSpan.FromMilliseconds(20));
                var discovery = new EmulatorDiscovery(new FakeEmulatorEnv());
                var capturedOptions = new List<MaaConnectOptions>();
                var session = new FakeSession
                {
                    NextFrame = new MaaImageFrame(16, 9, 3, new byte[16 * 9 * 3]),
                    ConnectControllerHandler = (opts, _) =>
                    {
                        capturedOptions.Add(opts);
                        return Task.FromResult(true);
                    }
                };
                var innerBuilder = new MaaConnectOptionsBuilder(
                    ensureTcpConnectedAsync: (_, _, _) => Task.FromResult(true),
                    resolveLdPlayerPidAsync: (_, _, _, _) => Task.FromResult<(string?, int?)>((null, null)),
                    resolveMuMuInstallDir: (_, _, _) => @"D:\MuMu12");
                var recordingBuilder = new RecordingConnectOptionsBuilder(innerBuilder);
                var runtimeFactory = new FakeRuntimeFactory(session);
                var taskRunner = new TaskRunner(
                    tempDir,
                    runtimeFactory,
                    discovery,
                    postActionSystem: new NoopPostActionSystem(),
                    connectOptionsBuilder: recordingBuilder);
                var updateSvc = new UpdateService(tempDir, "2.0.0");

                using var mainVm = new MainViewModel(
                    tempDir,
                    configStore,
                    interfaceDoc,
                    discovery,
                    runtimeFactory,
                    taskRunner,
                    updateSvc,
                    new ImmediateDispatcher(),
                    new FakeDialogService(),
                    connectOptionsBuilder: recordingBuilder);

                mainVm.Connection.PresetName = "MuMu 模拟器 12";
                mainVm.Connection.AdbPath = @"D:\MuMu12\shell\adb.exe";
                mainVm.Connection.Address = "127.0.0.1:16448";
                mainVm.Connection.MumuInstallDir = @"D:\MuMu12";
                mainVm.Connection.TouchMode = "Auto";
                configStore.Current.GetActiveProfile().Connection.ScreencapMethod = MaaAdbScreencapMethods.Encode;

                await mainVm.Connection.TestConnectionAsync();
                await mainVm.Connection.BenchmarkScreencapAsync();

                Assert.Equal(2, recordingBuilder.DetailedCallCount);
                Assert.Equal(2, capturedOptions.Count);

                // Both TestConnectionAsync and BenchmarkScreencapAsync must emit identical full MaaConnectOptions
                var testOpts = capturedOptions[0];
                var benchOpts = capturedOptions[1];
                Assert.Equal(testOpts.AdbPath, benchOpts.AdbPath);
                Assert.Equal(testOpts.Address, benchOpts.Address);
                Assert.Equal(testOpts.ScreencapMethods, benchOpts.ScreencapMethods);
                Assert.Equal(testOpts.InputMethods, benchOpts.InputMethods);
                Assert.Equal(testOpts.ConfigJson, benchOpts.ConfigJson);
                Assert.Equal(MaaAdbScreencapMethods.Encode | MaaAdbScreencapMethods.EmulatorExtras, testOpts.ScreencapMethods);
                Assert.Equal(MaaAdbInputMethods.Default | MaaAdbInputMethods.EmulatorExtras, testOpts.InputMethods);

                using var doc = JsonDocument.Parse(testOpts.ConfigJson);
                var mumu = doc.RootElement.GetProperty("extras").GetProperty("mumu");
                Assert.True(mumu.GetProperty("enable").GetBoolean());
                Assert.Equal(@"D:\MuMu12", mumu.GetProperty("path").GetString());
                Assert.Equal(2, mumu.GetProperty("index").GetInt32());
            }
            finally
            {
                try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
            }
        });

        runner.AddAsync("MainVm.TaskRunner_ReResolvesLdPidAfterLaunchEmulatorOnConnectFail", async () =>
        {
            var tempDir = Path.Combine(Path.GetTempPath(), $"haa-wpf-ldretry-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            try
            {
                var emulatorLaunched = false;
                var connectOptions = new List<MaaConnectOptions>();
                var session = new FakeSession
                {
                    ConnectControllerHandler = (opts, _) =>
                    {
                        connectOptions.Add(opts);
                        return Task.FromResult(emulatorLaunched);
                    }
                };
                var builder = new MaaConnectOptionsBuilder(
                    ensureTcpConnectedAsync: (_, _, _) => Task.FromResult(true),
                    resolveLdPlayerPidAsync: (_, _, _, _) => emulatorLaunched
                        ? Task.FromResult<(string?, int?)>((@"D:\LD9", 8421))
                        : Task.FromResult<(string?, int?)>((@"D:\LD9", null)),
                    resolveMuMuInstallDir: (_, _, _) => null);

                var configStore = new ConfigStore(tempDir, interfaceDoc, TimeSpan.FromMilliseconds(20));
                var discovery = new EmulatorDiscovery(new FakeEmulatorEnv());
                var runtimeFactory = new FakeRuntimeFactory(session);
                var taskRunner = new TaskRunner(
                    repoRoot,
                    runtimeFactory,
                    discovery,
                    agentLauncher: new FakeAgentLauncher(),
                    postActionSystem: new NoopPostActionSystem(),
                    launchEmulatorFunc: (_, _) =>
                    {
                        emulatorLaunched = true;
                        return true;
                    },
                    connectOptionsBuilder: builder);
                var updateSvc = new UpdateService(tempDir, "2.0.0");

                using var mainVm = new MainViewModel(
                    tempDir,
                    configStore,
                    interfaceDoc,
                    discovery,
                    runtimeFactory,
                    taskRunner,
                    updateSvc,
                    new ImmediateDispatcher(),
                    new FakeDialogService(),
                    connectOptionsBuilder: builder);

                mainVm.Connection.PresetName = "雷电模拟器";
                mainVm.Connection.AdbPath = @"D:\LD9\adb.exe";
                mainVm.Connection.Address = "emulator-5554";
                mainVm.Connection.EmulatorPath = @"D:\LD9\dnplayer.exe";
                mainVm.Connection.LdInstallDir = @"D:\LD9";
                mainVm.Connection.RestartAdbServerOnFail = false;
                mainVm.Connection.LaunchEmulatorOnConnectFail = true;
                mainVm.Connection.EmulatorLaunchWaitSeconds = 5;
                configStore.Current.GetActiveProfile().Connection.ScreencapMethod = MaaAdbScreencapMethods.Encode;

                mainVm.TaskQueue.ClearSelectionCommand.Execute(null);
                mainVm.TaskQueue.Tasks.First(t => t.Model.Entry == "Dungeon.Entry").IsEnabled = true;

                await mainVm.TaskQueue.LinkStartOrStopAsync();

                Assert.True(emulatorLaunched);
                Assert.Equal(2, connectOptions.Count);
                Assert.Equal("{}", connectOptions[0].ConfigJson);
                Assert.Equal(MaaAdbScreencapMethods.Encode, connectOptions[0].ScreencapMethods);
                Assert.Contains("\"ld\"", connectOptions[1].ConfigJson);
                Assert.Contains("\"pid\":8421", connectOptions[1].ConfigJson);
                Assert.Equal(MaaAdbScreencapMethods.Encode | MaaAdbScreencapMethods.EmulatorExtras, connectOptions[1].ScreencapMethods);
            }
            finally
            {
                try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
            }
        });
    }

    private static void AssertAllExtrasDisabled(ConnectionViewModel vm)
    {
        Assert.False(vm.LdExtrasEnabled);
        Assert.False(vm.MumuExtrasEnabled);
        Assert.False(vm.AvdExtrasEnabled);
        Assert.False(vm.ModAvdExtrasEnabled);
        Assert.False(vm.AndrowsExtrasEnabled);
    }

    private static void AssertSingleExtraEnabled(
        ConnectionViewModel vm,
        bool ld = false,
        bool mumu = false,
        bool avd = false,
        bool modAvd = false,
        bool androws = false)
    {
        Assert.Equal(ld, vm.LdExtrasEnabled);
        Assert.Equal(mumu, vm.MumuExtrasEnabled);
        Assert.Equal(avd, vm.AvdExtrasEnabled);
        Assert.Equal(modAvd, vm.ModAvdExtrasEnabled);
        Assert.Equal(androws, vm.AndrowsExtrasEnabled);
    }
}
