//using System;
//using EntJoy.Collections;
//using NativeTranspiler;
//using NativeTranspiler.Bindings;

//namespace EntJoySample.NativeReferenceSample
//{
//    internal static class NativeReferenceSample
//    {
//        // 原生静态函数只读取 Value，写入始终由托管侧完成。
//        [NativeTranspile]
//        public static void ReadNativeReference(NativeReference<int> reference, NativeArray<int> output)
//        {
//            output[0] = reference.Value + 1;
//            output[1] = reference.Value * 2;
//        }

//        public static void Main()
//        {
//            var reference = new NativeReference<int>(10, Allocator.Persistent);
//            try
//            {
//                reference.Value += 5;
//                Console.WriteLine($"Value: {reference.Value}");

//                reference.Value = 20;
//                using var output = new NativeArray<int>(2, Allocator.Persistent);
//                NativeExports.ReadNativeReference(reference, output);
//                Console.WriteLine($"Native: value={reference.Value} outputs={output[0]},{output[1]}");
//            }
//            finally
//            {
//                reference.Dispose();
//                Console.WriteLine($"Dispose: created={reference.IsCreated}");
//            }
//        }
//    }
//}
