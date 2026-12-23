using EntJoy.Collections;
using NativeTranspiler;
using NativeTranspiler.Bindings;

namespace NativeTranspilerFixture;

public static class NativeListFixture
{
    [NativeTranspile]
    public static void AddNative(NativeList<int> list, int value) => list.Add(value);

    [NativeTranspile]
    public static void InsertNative(NativeList<int> list, int index, int value) => list.Insert(index, value);

    [NativeTranspile]
    public static void RemoveAtNative(NativeList<int> list, int index) => list.RemoveAt(index);

    [NativeTranspile]
    public static void RemoveAtSwapBackNative(NativeList<int> list, int index) => list.RemoveAtSwapBack(index);

    [NativeTranspile]
    public static void ClearNative(NativeList<int> list) => list.Clear();

    [NativeTranspile]
    public static void EnsureCapacityNative(NativeList<int> list, int min) => list.EnsureCapacity(min);

    [NativeTranspile]
    public static void ResizeNative(NativeList<int> list, int newLength, int clearMemory)
        => list.Resize(newLength, clearMemory != 0 ? NativeArrayOptions.ClearMemory : NativeArrayOptions.UninitializedMemory);

    [NativeTranspile]
    public static void TrimExcessNative(NativeList<int> list) => list.TrimExcess();

    public static void Run()
    {
        using var native = new NativeList<int>(1);
        using var managed = new NativeList<int>(1);
        Step("Add(7)", native, managed, l => l.Add(7), l => NativeExports.AddNative(l, 7), expectInvalidated: false);
        Step("Add(9)", native, managed, l => l.Add(9), l => NativeExports.AddNative(l, 9), expectInvalidated: true);
        Step("Insert(1,8)", native, managed, l => l.Insert(1, 8), l => NativeExports.InsertNative(l, 1, 8), expectInvalidated: false);
        Step("Insert(0,5)", native, managed, l => l.Insert(0, 5), l => NativeExports.InsertNative(l, 0, 5), expectInvalidated: false);
        Step("Insert(2,99) grow", native, managed, l => l.Insert(2, 99), l => NativeExports.InsertNative(l, 2, 99), expectInvalidated: true);
        Step("RemoveAt(2)", native, managed, l => l.RemoveAt(2), l => NativeExports.RemoveAtNative(l, 2), expectInvalidated: false);
        Step("RemoveAtSwapBack(1)", native, managed, l => l.RemoveAtSwapBack(1), l => NativeExports.RemoveAtSwapBackNative(l, 1), expectInvalidated: false);
        Step("Resize(10, ClearMemory)", native, managed,
            l => l.Resize(10, NativeArrayOptions.ClearMemory),
            l => NativeExports.ResizeNative(l, 10, 1), expectInvalidated: true);
        Step("Resize(6, UninitializedMemory)", native, managed,
            l => l.Resize(6, NativeArrayOptions.UninitializedMemory),
            l => NativeExports.ResizeNative(l, 6, 0), expectInvalidated: false);
        Step("TrimExcess", native, managed, l => l.TrimExcess(), l => NativeExports.TrimExcessNative(l), expectInvalidated: true);
        Step("EnsureCapacity(6) no-op", native, managed, l => l.EnsureCapacity(6), l => NativeExports.EnsureCapacityNative(l, 6), expectInvalidated: false);
        Step("EnsureCapacity(32)", native, managed, l => l.EnsureCapacity(32), l => NativeExports.EnsureCapacityNative(l, 32), expectInvalidated: true);
        Step("Clear", native, managed, l => l.Clear(), l => NativeExports.ClearNative(l), expectInvalidated: false);
        Step("Add(42)", native, managed, l => l.Add(42), l => NativeExports.AddNative(l, 42), expectInvalidated: false);
        Step("RemoveAtSwapBack(0)", native, managed, l => l.RemoveAtSwapBack(0), l => NativeExports.RemoveAtSwapBackNative(l, 0), expectInvalidated: false);
        Console.WriteLine("PASS: native list mutations match managed length/capacity/order and BufferVersion invalidation after every step.");
    }

    public static void RunAbortProbe(string probe)
    {
        using var list = new NativeList<int>(2);
        list.Add(1);
        switch (probe)
        {
            case "insert-index": NativeExports.InsertNative(list, 99, 2); break;
            case "remove-index": NativeExports.RemoveAtNative(list, 99); break;
            case "swapback-index": NativeExports.RemoveAtSwapBackNative(list, -1); break;
            case "resize-negative": NativeExports.ResizeNative(list, -1, 0); break;
            case "ensure-negative": NativeExports.EnsureCapacityNative(list, -1); break;
            case "ensure-overflow": NativeExports.EnsureCapacityNative(list, int.MaxValue); break;
            default: throw new ArgumentException("Unknown list abort probe: " + probe);
        }
        throw new InvalidOperationException("Native list failure probe returned without terminating: " + probe);
    }

    private static void Step(string name, NativeList<int> native, NativeList<int> managed,
        Action<NativeList<int>> managedAction, Action<NativeList<int>> nativeAction, bool expectInvalidated)
    {
        var managedView = managed.AsArray();
        var nativeView = native.AsArray();
        managedAction(managed);
        nativeAction(native);
        if (native.Length != managed.Length || native.Capacity != managed.Capacity)
            throw new InvalidOperationException($"{name}: shape mismatch native=({native.Length},{native.Capacity}) managed=({managed.Length},{managed.Capacity})");
        if (!native.AsReadOnlySpan().SequenceEqual(managed.AsReadOnlySpan()))
            throw new InvalidOperationException($"{name}: element sequence mismatch.");
        if (managedView.IsCreated != nativeView.IsCreated || managedView.IsCreated != !expectInvalidated)
            throw new InvalidOperationException($"{name}: view validity mismatch managed={managedView.IsCreated} native={nativeView.IsCreated} expectedInvalidated={expectInvalidated}");
    }
}
