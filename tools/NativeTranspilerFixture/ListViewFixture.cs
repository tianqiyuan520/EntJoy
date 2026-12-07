using EntJoy.Collections;
using NativeTranspiler;
using NativeTranspiler.Bindings;

namespace NativeTranspilerFixture;

public static class ListViewFixture
{
    [NativeTranspile]
    public static void GrowListCpp(NativeList<int> list) => list.Resize(64);

    [NativeTranspile]
    public static void AppendFirstCpp(NativeList<int> list) => list.Add(list[0]);

#if ENTJOY_FIXTURE_ISPC
    [NativeTranspile(Target = BackendTarget.Ispc)]
    public static void GrowListIspc(NativeList<int> list)
    {
        list.Resize(64);
        list.Resize(128);
    }

    [NativeTranspile(Target = BackendTarget.Ispc)]
    public static void ResizeThroughTwoViews(NativeList<int> first, NativeList<int> second)
    {
        first.Resize(32);
        int observed = second.Length;
        second.Resize(128);
        first[0] = observed;
        second[1] = first.Capacity;
    }
#endif

    public static void Run()
    {
        Check(NativeExports.GrowListCpp, 64);
        using var list = new NativeList<int>(1);
        var alias = list;
        alias.Add(12345);
        NativeExports.AppendFirstCpp(alias);
        if (!list.AsReadOnlySpan().SequenceEqual(new[] { 12345, 12345 }))
            throw new InvalidOperationException("Native append did not preserve its source value during growth.");
#if ENTJOY_FIXTURE_ISPC
        Check(NativeExports.GrowListIspc, 128);
        using var first = new NativeList<int>(1);
        using var second = new NativeList<int>(1);
        first.Add(17);
        second.Add(23);
        NativeExports.ResizeThroughTwoViews(first, second);
        if (first.Length != 32 || second.Length != 128 || first[0] != 1 || second[1] != first.Capacity)
            throw new InvalidOperationException("Native list contexts shared state between independent lists.");
        var staleView = first.AsArray();
        NativeExports.ResizeThroughTwoViews(first, first);
        if (first.Length != 128 || first[0] != 32 || first[1] != first.Capacity || second.Length != 128)
            throw new InvalidOperationException("Native list aliases did not share their length and storage.");
        try { _ = staleView[0]; }
        catch (ObjectDisposedException) { staleView = default; }
        if (staleView.IsCreated)
            throw new InvalidOperationException("A native alias resize left a stale view live.");
#endif
        Console.WriteLine("PASS native list view generation");
    }

    private static void Check(Action<NativeList<int>> grow, int expectedLength)
    {
        using var list = new NativeList<int>(1);
        var alias = list;
        alias.Add(51);
        var view = alias.AsArray().AsReadOnly();
        grow(alias);
        if (list.Length != expectedLength || list.AsArray()[0] != 51)
            throw new InvalidOperationException("Native growth did not preserve the list.");
        try { _ = view[0]; }
        catch (ObjectDisposedException) { return; }
        throw new InvalidOperationException("A native resize left a stale view live.");
    }
}
