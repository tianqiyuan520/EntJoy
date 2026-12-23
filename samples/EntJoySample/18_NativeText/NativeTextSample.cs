//using EntJoy.ECS;

//namespace EntJoySample.NativeText
//{
//    internal static class NativeTextSample
//    {
//        public static void Main()
//        {
//            using var world = new World("Native text");

//            // 不需要定义组件：直接演示 World 字符串表与 FixedString64。
//            // GetOrAdd：相同文本复用同一个 StringId；Get 取回原文。
//            StringId name = world.Strings.GetOrAdd("伤害");
//            int amount = 1234;
//            string display = $"{world.Strings.Get(name)} {amount}";

//            // FixedString64 是内联 UTF-8 短文本；From 超长时抛出异常，不截断。
//            FixedString64 rendered = FixedString64.From(display);

//            Console.WriteLine($"Display: {display}");
//            Console.WriteLine($"FixedString64: {rendered}");
//        }
//    }
//}
