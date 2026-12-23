//using EntJoy.Collections;
//using EntJoy.JobSystem;
//using NativeTranspiler;

//namespace EntJoySample.AutoSimdControlFlow
//{
//    /// <summary>varying 循环中按 lane 提前返回：保留此前写回，停止该 index 的后续迭代。</summary>
//    [NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
//    public struct AutoSimdEarlyReturnJob : IJobParallelFor
//    {
//        public NativeArray<int> Limits, Values, Output;
//        public int Stride;

//        public void Execute(int index)
//        {
//            int limit = Limits[index];
//            int baseIndex = index * Stride;
//            for (int i = 0; i < limit; i++)
//            {
//                int value = Values[i];
//                // 每个 index 独立退出；同组中更晚的 lane 不受影响。
//                if (value < 0) return;
//                Output[baseIndex + i] = value * 2;
//            }
//            Output[baseIndex + Stride - 1] = -777;
//        }
//    }

//    /// <summary>多语句 if/else：写回与两个局部累加器由互补 guard 掩码分别更新。</summary>
//    [NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
//    public struct AutoSimdMaskedBranchJob : IJobParallelFor
//    {
//        public NativeArray<int> Limits, Values, Output;
//        public int Stride;

//        public void Execute(int index)
//        {
//            int limit = Limits[index];
//            int total = 0;
//            int count = 0;
//            int baseIndex = index * Stride;
//            for (int i = 0; i < limit; i++)
//            {
//                int value = Values[i];
//                if ((value & 1) == 0)
//                {
//                    Output[baseIndex + i] = value;
//                    total += value;
//                    count++;
//                }
//                else
//                {
//                    Output[baseIndex + i] = -value;
//                    total -= value;
//                    count += 2;
//                }
//            }
//            Output[baseIndex + Stride - 1] = total + count;
//        }
//    }

//    /// <summary>写回先读取 sum，随后更新触发 StraightLine 拒绝，由通用生成器处理提前 return。</summary>
//    [NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
//    public struct AutoSimdGeneralFallbackReturnJob : IJobParallelFor
//    {
//        public NativeArray<int> Limits, Output;
//        public int Stride;

//        public void Execute(int index)
//        {
//            int limit = Limits[index];
//            int sum = 0;
//            int baseIndex = index * Stride;
//            for (int i = 0; i < limit; i++)
//            {
//                Output[baseIndex + i] = sum;
//                sum += i;
//                // 返回时已写出的槽位保留，其余槽位保持初值。
//                if (sum > 4) return;
//            }
//            Output[baseIndex + Stride - 1] = -777;
//        }
//    }

//    public static class AutoSimdControlFlowExample
//    {
//        private const int Count = 37;
//        private const int Fill = -999;

//        // 三个示例共享同一批 index；期望值在托管侧按相同输入逐元素计算。
//        public static int Main()
//        {
//            JobScheduler.Initialize();
//            int failures = 0;
//            failures += CheckEarlyReturn();
//            failures += CheckMaskedBranch();
//            failures += CheckGeneralFallback();
//            Console.WriteLine(failures == 0
//                ? "通过：AutoSIMD 控制流示例与托管预期一致。"
//                : $"失败：AutoSIMD 控制流示例共有 {failures} 处不一致。");
//            return failures == 0 ? 0 : 1;
//        }

//        private static NativeArray<int> Create(int length, Func<int, int> valueAt)
//        {
//            var array = new NativeArray<int>(length, Allocator.Persistent);
//            for (int i = 0; i < length; i++) array[i] = valueAt(i);
//            return array;
//        }

//        private static int CheckEarlyReturn()
//        {
//            const int stride = 6;
//            using var limits = Create(Count, i => i % 5 + 1);
//            using var values = Create(stride, i => i == 3 ? -4 : i + 1);
//            using var output = Create(Count * stride, i => Fill);

//            new AutoSimdEarlyReturnJob { Limits = limits, Values = values, Output = output, Stride = stride }
//                .Schedule(Count, 8).Complete();

//            int failures = 0;
//            for (int index = 0; index < Count; index++)
//            {
//                int[] expected = new int[stride];
//                Array.Fill(expected, Fill);
//                bool returned = false;
//                for (int i = 0; i < limits[index]; i++)
//                {
//                    int value = values[i];
//                    if (value < 0) { returned = true; break; }
//                    expected[i] = value * 2;
//                }
//                if (!returned) expected[stride - 1] = -777;
//                for (int i = 0; i < stride; i++)
//                    if (output[index * stride + i] != expected[i]) failures++;
//            }
//            Console.WriteLine($"[{(failures == 0 ? "通过" : "失败")}] varying 循环提前 return：{failures} 处不一致");
//            return failures;
//        }

//        private static int CheckMaskedBranch()
//        {
//            const int stride = 8;
//            using var limits = Create(Count, i => i % 5 + 1);
//            using var values = Create(stride, i => (i * 7 + 3) % 13 - 6);
//            using var output = Create(Count * stride, i => Fill);

//            new AutoSimdMaskedBranchJob { Limits = limits, Values = values, Output = output, Stride = stride }
//                .Schedule(Count, 8).Complete();

//            int failures = 0;
//            for (int index = 0; index < Count; index++)
//            {
//                int[] expected = new int[stride];
//                Array.Fill(expected, Fill);
//                int total = 0;
//                int count = 0;
//                for (int i = 0; i < limits[index]; i++)
//                {
//                    int value = values[i];
//                    if ((value & 1) == 0)
//                    {
//                        expected[i] = value;
//                        total += value;
//                        count++;
//                    }
//                    else
//                    {
//                        expected[i] = -value;
//                        total -= value;
//                        count += 2;
//                    }
//                }
//                expected[stride - 1] = total + count;
//                for (int i = 0; i < stride; i++)
//                    if (output[index * stride + i] != expected[i]) failures++;
//            }
//            Console.WriteLine($"[{(failures == 0 ? "通过" : "失败")}] 多语句 if/else 分支副作用：{failures} 处不一致");
//            return failures;
//        }

//        private static int CheckGeneralFallback()
//        {
//            const int stride = 6;
//            using var limits = Create(Count, i => i % 5 + 1);
//            using var output = Create(Count * stride, i => Fill);

//            new AutoSimdGeneralFallbackReturnJob { Limits = limits, Output = output, Stride = stride }
//                .Schedule(Count, 8).Complete();

//            int failures = 0;
//            for (int index = 0; index < Count; index++)
//            {
//                int[] expected = new int[stride];
//                Array.Fill(expected, Fill);
//                int sum = 0;
//                bool returned = false;
//                for (int i = 0; i < limits[index]; i++)
//                {
//                    expected[i] = sum;
//                    sum += i;
//                    if (sum > 4) { returned = true; break; }
//                }
//                if (!returned) expected[stride - 1] = -777;
//                for (int i = 0; i < stride; i++)
//                    if (output[index * stride + i] != expected[i]) failures++;
//            }
//            Console.WriteLine($"[{(failures == 0 ? "通过" : "失败")}] 标量累加器回退与提前 return：{failures} 处不一致");
//            return failures;
//        }
//    }
//}
