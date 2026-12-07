using EntJoy.JobSystem;
using NativeTranspiler.Bindings;

namespace NativeTranspilerFixture;

public static class ReloadFixture
{
    public static void Run(string stagingDirectory, string? mismatchedModule)
    {
        Directory.CreateDirectory(stagingDirectory);
        const string entry = "SharpNative_NativeTranspilerFixture_ListViewFixture_GrowListCpp";
        var slot = new NativeJobScheduler.NativeExportSlot();
        IntPtr original = CurrentExport();
        int generation = NativeJobScheduler.DelegateCacheGeneration;
        if (mismatchedModule != null)
        {
            var mismatch = NativeJobScheduler.ReloadNativeLibrary(mismatchedModule);
            if (mismatch.Outcome != NativeReloadOutcome.LayoutMismatch || mismatch.Drained
                || NativeJobScheduler.DelegateCacheGeneration != generation || CurrentExport() != original)
                throw new InvalidOperationException($"Changed bindings were not refused: {mismatch}");
            Console.WriteLine("PASS native reload rejected changed bindings");
        }
        bool deny = true;
        IntPtr staged = IntPtr.Zero;
        NativeJobScheduler.RegisterReloadCallback(() =>
        {
            using var scope = NativeJobScheduler.EnterNativeExports(registration: true);
            staged = slot.GetScoped(entry);
            int currentOnAnotherThread = Task.Run(() =>
            {
                NativeJobScheduler.RegisterJobFieldWriter(typeof(ReloadFixture), (Action)(() => { }));
                return NativeJobScheduler.DelegateCacheGeneration;
            }).WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            if (currentOnAnotherThread != generation || staged == original)
                throw new InvalidOperationException("Reload exposed the candidate on another thread.");
            if (deny) throw new InvalidOperationException("Fixture registration refusal.");
        });

        string busyPath = Stage("busy");
        using (var scope = NativeJobScheduler.EnterNativeExports())
        {
            var busy = Task.Run(() => NativeJobScheduler.ReloadNativeLibrary(busyPath))
                .WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            if (busy.Outcome != NativeReloadOutcome.Busy || busy.Drained)
                throw new InvalidOperationException($"An active native export scope did not block reload: {busy}");
        }

        var rejected = NativeJobScheduler.ReloadNativeLibrary(Stage("refused"));
        if (rejected.Outcome != NativeReloadOutcome.RegistrationFailed || !rejected.Message.Contains("Fixture registration refusal")
            || NativeJobScheduler.DelegateCacheGeneration != generation || CurrentExport() != original)
            throw new InvalidOperationException($"Registration refusal changed the active module: {rejected}");
        ListViewFixture.Run();

        deny = false;
        string acceptedPath = Stage("accepted");
        var accepted = NativeJobScheduler.ReloadNativeLibrary(acceptedPath);
        if (!accepted.Swapped || !accepted.Drained || accepted.Generation == generation
            || CurrentExport() != staged || staged == original)
            throw new InvalidOperationException($"Candidate was not published atomically: {accepted}");
        if (NativeJobScheduler.ReloadNativeLibrary(acceptedPath).Outcome != NativeReloadOutcome.NoChange)
            throw new InvalidOperationException("Reloading the active path should be a no-op.");
        ListViewFixture.Run();

        if (OperatingSystem.IsWindows())
        {
            CheckMapped(busyPath, expected: false);
            CheckMapped(Path.Combine(AppContext.BaseDirectory, "NativeTranspiled.dll"), expected: false);
            CheckMapped(acceptedPath, expected: true);
        }

        Console.WriteLine("PASS native reload refusal, publication, reclamation and direct calls");

        IntPtr CurrentExport()
        {
            using var scope = NativeJobScheduler.EnterNativeExports();
            return slot.GetScoped(entry);
        }

        string Stage(string name)
        {
            string source = Path.Combine(AppContext.BaseDirectory, "NativeTranspiled.dll");
            string path = Path.Combine(stagingDirectory, name + ".dll");
            File.Copy(source, path, overwrite: true);
            File.Copy(Path.ChangeExtension(source, ".layout.json"), Path.ChangeExtension(path, ".layout.json"), overwrite: true);
            return Path.GetFullPath(path);
        }
    }

    private static void CheckMapped(string path, bool expected)
    {
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        foreach (System.Diagnostics.ProcessModule module in process.Modules)
            if (string.Equals(module.FileName, path, StringComparison.OrdinalIgnoreCase))
            {
                if (!expected) throw new InvalidOperationException($"Retired module is still mapped: {path}");
                return;
            }
        if (expected) throw new InvalidOperationException($"Active module is not mapped: {path}");
    }
}
