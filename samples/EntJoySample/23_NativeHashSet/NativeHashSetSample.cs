//using System;
//using EntJoy.Collections;
//using NativeTranspiler;
//using NativeTranspiler.Bindings;

//namespace EntJoySample.NativeHashSetSample
//{
//    internal static class NativeHashSetSample
//    {
//        // 原生静态函数只读查询集合，不添加、删除或清空元素。
//        [NativeTranspile]
//        public static void ReadNativeHashSet(NativeHashSet<int> set, NativeArray<int> output)
//        {
//            output[0] = set.Count;
//            output[1] = set.Capacity;
//            output[2] = set.Contains(2) ? 1 : 0;
//            output[3] = set.Contains(5) ? 1 : 0;
//            output[4] = set.Contains(3) ? 1 : 0;
//        }

//        public static void Main()
//        {
//            var set = new NativeHashSet<int>(4, Allocator.Persistent);
//            try
//            {
//                // 托管侧添加并删除元素 1，留下 2、3、4；容量增长到 8。
//                set.Add(1);
//                set.Add(2);
//                set.Add(3);
//                set.Remove(1);
//                set.Add(4);
//                Console.WriteLine($"Set: count={set.Count} has2={set.Contains(2)} has4={set.Contains(4)}");

//                using var output = new NativeArray<int>(5, Allocator.Persistent);
//                NativeExports.ReadNativeHashSet(set, output);
//                Console.WriteLine($"Native: count={output[0]} capacity={output[1]} has2={output[2] == 1} has5={output[3] == 1} has3={output[4] == 1}");
//            }
//            finally
//            {
//                set.Dispose();
//                Console.WriteLine($"Dispose: created={set.IsCreated}");
//            }
//        }
//    }
//}
