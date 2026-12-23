using System;

namespace EntJoy.Collections
{
    internal static class JobExecutionContext
    {
        [ThreadStatic] internal static int Depth;
    }
}
