using EntJoy.Collections;
using EntJoy.JobSystem;
using NativeTranspiler;

namespace NativeTranspilerFixture
{
    /// <summary>
    /// bool 变体测量用 job：循环内的 if 由 bool 字段控制，是 bool 特化唯一有意义的形态。
    /// </summary>
    [NativeTranspile(Target = BackendTarget.Cpp)]
    public struct BoolVariantBenchJob : IJobParallelFor
    {
        public NativeArray<int> Values;
        public NativeArray<int> Candidates;
        public int CandidateCount;
        public int Epsilon;
        public bool IgnoreSelf;

        public void Execute(int index)
        {
            int value = Values[index];
            int best = int.MaxValue;
            for (int i = 0; i < CandidateCount; i++)
            {
                int diff = Candidates[i] - value;
                if (IgnoreSelf && diff == 0) continue;
                int distance = diff < 0 ? -diff : diff;
                if (distance < best) best = distance;
            }
            Values[index] = best < Epsilon ? best : Epsilon;
        }
    }
}
