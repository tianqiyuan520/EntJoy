//using System;
//using EntJoy.Collections;
//using NativeTranspiler;
//using NativeTranspiler.Bindings;

//namespace EntJoySample.NativeHashMapSample
//{
//    internal static class NativeHashMapSample
//    {
//        // 原生静态函数只读查询表，不修改键值或容量。
//        [NativeTranspile]
//        public static void ReadNativeHashMap(NativeHashMap<int, int> map, NativeArray<int> output)
//        {
//            output[0] = map.Count;
//            output[1] = map.Capacity;
//            int value = 0;
//            output[2] = map.TryGetValue(2, out value) ? value : -1;
//            output[3] = map.ContainsKey(3) ? 1 : 0;
//            output[4] = map.ContainsKey(5) ? 1 : 0;
//        }

//        public static void Main()
//        {
//            var map = new NativeHashMap<int, int>(4, Allocator.Persistent);
//            try
//            {
//                // 托管侧写入并删除键 1，留下键 2=25、3=30；容量增长到 8。
//                map.TryAdd(1, 10);
//                map.TryAdd(2, 20);
//                map.TrySetValue(2, 25);
//                map.TryAdd(3, 30);
//                map.Remove(1);
//                Console.WriteLine($"Table: count={map.Count} 2={Get(map, 2)} 3={Get(map, 3)}");

//                using var output = new NativeArray<int>(5, Allocator.Persistent);
//                NativeExports.ReadNativeHashMap(map, output);
//                Console.WriteLine($"Native: count={output[0]} capacity={output[1]} value2={output[2]} has3={output[3] == 1} has5={output[4] == 1}");
//            }
//            finally
//            {
//                map.Dispose();
//                Console.WriteLine($"Dispose: created={map.IsCreated}");
//            }
//        }

//        private static int Get(NativeHashMap<int, int> map, int key)
//            => map.TryGetValue(key, out int value) ? value : -1;
//    }
//}
