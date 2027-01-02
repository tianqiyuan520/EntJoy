using System;
using System.IO;
using EntJoy.JobSystem;
using Xunit;

namespace HotReload.Tests
{
    /// <summary>
    /// Native module unload probe. Requires a built NativeTranspiled.dll (A/B copies) and a NativeDll.dll
    /// available to the test process; skips when the native fixture is not provided.
    /// </summary>
    [Collection("HotReloadNative")]
    public class HotReloadUnloadTests
    {
        [Fact]
        public void ReloadNativeLibrary_ReleasesOldModuleFile()
        {
            string fixture = Environment.GetEnvironmentVariable("ENTJOY_HOTRELOAD_FIXTURE_DIR") ?? "";
            string source = Path.Combine(fixture, "NativeTranspiled.dll");
            if (string.IsNullOrEmpty(fixture) || !File.Exists(source)) return;
            Assert.True(NativeJobScheduler.IsNativeAvailable,
                "ENTJOY_HOTRELOAD_FIXTURE_DIR was provided but NativeDll.dll could not be loaded; copy NativeDll.dll next to the test assembly.");

            NativeJobScheduler.Initialize(2);
            string dir = Path.Combine(Path.GetTempPath(), "entjoy-hotreload-unload-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                string a = Path.Combine(dir, "NativeTranspiledA.dll");
                string b = Path.Combine(dir, "NativeTranspiledB.dll");
                File.Copy(source, a);
                File.Copy(source, b);

                var first = NativeJobScheduler.ReloadNativeLibrary(a);
                Assert.Equal(NativeReloadOutcome.Swapped, first.Outcome);
                Assert.True(NativeJobScheduler.TryGetNativeExportPtr("NativeTranspiled_GetAbiVersion", out _));

                var second = NativeJobScheduler.ReloadNativeLibrary(b);
                Assert.Equal(NativeReloadOutcome.Swapped, second.Outcome);
                Assert.True(NativeJobScheduler.TryGetNativeExportPtr("NativeTranspiled_GetAbiVersion", out _));

                // On Windows a still-loaded DLL keeps its file locked; successful deletion proves the old
                // module was released after the second reload.
                File.Delete(a);
                Assert.False(File.Exists(a));
            }
            finally
            {
                try { Directory.Delete(dir, recursive: true); } catch { }
                NativeJobScheduler.Shutdown();
            }
        }
    }
}
