using System.IO;
using System.Linq;
using Xunit;

namespace NativeTranspiler.Tests
{
    public class NativeContainerStaticProbeTests
    {
        [Fact]
        public void StaticFunctionAcceptsCollectionsContainerParametersInCpp()
        {
            const string source = @"using NativeTranspiler;
using EntJoy.Collections;
public static class ContainerStaticProbe
{
    [NativeTranspile(AutoSIMD = AutoSIMD.Disabled)]
    public static int Read(NativeReference<int> reference, NativeHashMap<int, int> map,
        NativeHashSet<int> set, NativeQueue<int> queue, NativeRingQueue<int> ring)
    {
        int value = 0;
        if (!map.TryGetValue(2, out value)) value = -1;
        int head = 0;
        if (!queue.TryPeek(out head)) head = -1;
        int ringHead = 0;
        if (!ring.TryPeek(out ringHead)) ringHead = -1;
        return reference.Value + value + (map.ContainsKey(2) ? map.Count : 0)
            + (set.Contains(2) ? set.Count : 0) + head + ringHead + (ring.IsFull ? 1 : 0);
    }
}";
            var result = GeneratorHarness.EmitFor(source);
            Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
            Assert.Contains("ContainerStaticProbe_Read", result.Cpp);
            Assert.Contains("NativeHashMapView", result.Cpp);
            Assert.Contains("MakeNativeHashMapViewFromManaged<int, int>(map_ptr)", result.Cpp);
            Assert.Contains("MakeNativeHashSetViewFromManaged<int>(set_ptr)", result.Cpp);
            Assert.Contains("MakeNativeQueueViewFromManaged<int>(queue_ptr)", result.Cpp);
            Assert.Contains("MakeNativeRingQueueViewFromManaged<int>(ring_ptr)", result.Cpp);
            Assert.Contains("const void* map_ptr", result.Cpp);
            Assert.Contains("const void* queue_ptr", result.Cpp);
        }

        [Fact]
        public void StaticFunctionAcceptsCollectionsContainerParametersInIspc()
        {
            const string source = @"using NativeTranspiler;
using EntJoy.Collections;
public static class ContainerStaticProbe
{
    [NativeTranspile(Target = BackendTarget.Ispc)]
    public static int Read(NativeReference<int> reference, NativeHashMap<int, int> map,
        NativeHashSet<int> set, NativeQueue<int> queue, NativeRingQueue<int> ring)
    {
        int value = 0;
        if (!map.TryGetValue(2, out value)) value = -1;
        int head = 0;
        if (!queue.TryPeek(out head)) head = -1;
        int ringHead = 0;
        if (!ring.TryPeek(out ringHead)) ringHead = -1;
        return reference.Value + value + (map.ContainsKey(2) ? map.Count : 0)
            + (set.Contains(2) ? set.Count : 0) + head + ringHead + (ring.IsFull ? 1 : 0);
    }
}";
            var result = GeneratorHarness.EmitFor(source);
            Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
            string ispc = File.ReadAllText(Directory.GetFiles(result.OutputDir, "*ContainerStaticProbe_Read.ispc").Single());
            string wrapper = File.ReadAllText(Directory.GetFiles(result.OutputDir, "*ContainerStaticProbe_Read_wrapper.cpp").Single());
            Assert.Contains("uniform int32* uniform map_handle", ispc);
            Assert.Contains("uniform int32* uniform set_handle", ispc);
            Assert.Contains("uniform int32* uniform queue_handle", ispc);
            Assert.Contains("uniform int32* uniform ring_handle", ispc);
            Assert.Contains("reference_ptr[0]", ispc);
            Assert.Contains("_count(map_handle)", ispc);
            Assert.Contains("_contains_key(map_handle, 2)", ispc);
            Assert.Contains("_contains(set_handle, 2)", ispc);
            Assert.Contains("_peek_success(queue_handle)", ispc);
            Assert.Contains("_peek_success(ring_handle)", ispc);
            Assert.Contains("MakeNativeHashMapViewFromManaged<int, int>(map_ptr);", wrapper);
            Assert.Contains("MakeNativeHashSetViewFromManaged<int>(set_ptr);", wrapper);
            Assert.Contains("auto* map_handle = reinterpret_cast<int32_t*>(&map__view);", wrapper);
            Assert.Contains("auto* set_handle = reinterpret_cast<int32_t*>(&set__view);", wrapper);
            Assert.Contains("MakeNativeQueueViewFromManaged<int>(queue_ptr);", wrapper);
            Assert.Contains("MakeNativeRingQueueViewFromManaged<int>(ring_ptr);", wrapper);
            Assert.Contains("auto* queue_handle = reinterpret_cast<int32_t*>(&queue__view);", wrapper);
            Assert.Contains("auto* ring_handle = reinterpret_cast<int32_t*>(&ring__view);", wrapper);
            Assert.Contains("_count(const void* h)", wrapper);
        }

        [Fact]
        public void MultiTaskStaticFunctionAcceptsCollectionsContainerParametersInIspc()
        {
            const string source = @"using NativeTranspiler;
using EntJoy.Collections;
public static class ContainerStaticProbe
{
    [NativeTranspile(Target = BackendTarget.Ispc, UseISPC_MT = true)]
    public static void Touch(NativeHashMap<int, int> map, NativeHashSet<int> set, NativeArray<int> output)
    {
        output[0] = map.Count + set.Count;
    }
}";
            var result = GeneratorHarness.EmitFor(source);
            Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
            string ispc = File.ReadAllText(Directory.GetFiles(result.OutputDir, "*ContainerStaticProbe_Touch_mt.ispc").Single());
            string wrapper = File.ReadAllText(Directory.GetFiles(result.OutputDir, "*ContainerStaticProbe_Touch_mt_wrapper.cpp").Single());
            Assert.Contains("uniform int32* uniform map_handle", ispc);
            Assert.Contains("uniform int32* uniform set_handle", ispc);
            Assert.Contains("auto* map_handle = reinterpret_cast<int32_t*>(&map__view);", wrapper);
            Assert.Contains("auto* set_handle = reinterpret_cast<int32_t*>(&set__view);", wrapper);
        }

        [Fact]
        public void StaticFunctionAcceptsInCollectionsContainerParameters()
        {
            const string source = @"using NativeTranspiler;
using EntJoy.Collections;
public static class ContainerStaticInProbe
{
    [NativeTranspile]
    public static int ReadCpp(in NativeHashMap<int, int> map, in NativeHashSet<int> set,
        in NativeQueue<int> queue, in NativeRingQueue<int> ring)
        => map.Count + set.Count + (map.ContainsKey(2) ? map.Capacity : 0)
            + queue.Count + (ring.IsFull ? 1 : 0);

    [NativeTranspile(Target = BackendTarget.Ispc)]
    public static int ReadIspc(in NativeHashMap<int, int> map, in NativeHashSet<int> set,
        in NativeQueue<int> queue, in NativeRingQueue<int> ring)
        => map.Count + set.Count + (map.ContainsKey(2) ? map.Capacity : 0)
            + queue.Count + (ring.IsFull ? 1 : 0);
}";
            var result = GeneratorHarness.EmitFor(source);
            Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
            string cpp = File.ReadAllText(Directory.GetFiles(result.OutputDir, "*ContainerStaticInProbe_ReadCpp.cpp").Single());
            Assert.Contains("const void* map_ptr", cpp);
            Assert.Contains("MakeNativeHashMapViewFromManaged<int, int>(map_ptr)", cpp);
            Assert.Contains("MakeNativeHashSetViewFromManaged<int>(set_ptr)", cpp);
            Assert.Contains("MakeNativeQueueViewFromManaged<int>(queue_ptr)", cpp);
            Assert.Contains("MakeNativeRingQueueViewFromManaged<int>(ring_ptr)", cpp);
            string ispc = File.ReadAllText(Directory.GetFiles(result.OutputDir, "*ContainerStaticInProbe_ReadIspc.ispc").Single());
            string wrapper = File.ReadAllText(Directory.GetFiles(result.OutputDir, "*ContainerStaticInProbe_ReadIspc_wrapper.cpp").Single());
            Assert.Contains("uniform int32* uniform map_handle", ispc);
            Assert.Contains("uniform int32* uniform set_handle", ispc);
            Assert.Contains("uniform int32* uniform queue_handle", ispc);
            Assert.Contains("uniform int32* uniform ring_handle", ispc);
            Assert.Contains("MakeNativeHashMapViewFromManaged<int, int>(map_ptr)", wrapper);
            Assert.Contains("MakeNativeRingQueueViewFromManaged<int>(ring_ptr)", wrapper);
        }

        [Theory]
        [InlineData("public static NativeQueue<int> Read() => default;", "NativeQueue<int>")]
        [InlineData("public static void Read(ref NativeHashMap<int, int> map) { }", "NativeHashMap<int, int>")]
        [InlineData("public static void Read(out NativeHashSet<int> set) { set = default; }", "NativeHashSet<int>")]
        public void StaticFunctionRejectsContainerReturnAndRefOutAbi(string method, string container)
        {
            const string source = @"using NativeTranspiler;
using EntJoy.Collections;
public static class ContainerStaticAbiProbe
{
    [NativeTranspile]
    CONTAINER_METHOD
}";
            var result = GeneratorHarness.EmitFor(source.Replace("CONTAINER_METHOD", method));
            Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Id == "NT049"
                && diagnostic.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error
                && diagnostic.GetMessage().Contains(container));
        }

        [Fact]
        public void StaticHelperCallsWithResourceContainersFailWithMarker()
        {
            const string source = @"using NativeTranspiler;
using EntJoy.Collections;
public static class ContainerHelperAbiProbe
{
    [NativeTranspile]
    public static int Count(NativeHashMap<int, int> map) => map.Count;
    [NativeTranspile]
    public static int Call(NativeHashMap<int, int> map) => Count(map);
    [NativeTranspile(Target = BackendTarget.Ispc)]
    public static int CountIspc(NativeHashMap<int, int> map) => map.Count;
    [NativeTranspile(Target = BackendTarget.Ispc)]
    public static int CallIspc(NativeHashMap<int, int> map) => CountIspc(map);
}";
            var result = GeneratorHarness.EmitFor(source);
            string cpp = File.ReadAllText(Directory.GetFiles(result.OutputDir, "*ContainerHelperAbiProbe_Call.cpp").Single());
            string ispc = File.ReadAllText(Directory.GetFiles(result.OutputDir, "*ContainerHelperAbiProbe_CallIspc.ispc").Single());
            Assert.Contains("__ENTJOY_UNSUPPORTED_EXPR__ContainerArgument", cpp);
            Assert.Contains("__ENTJOY_UNSUPPORTED_EXPR__ContainerArgument", ispc);
        }
    }
}
