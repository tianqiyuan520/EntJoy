using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading;
using EntJoy.Collections;

namespace EntJoy.JobSystem
{
    internal static unsafe partial class NativeJobCore
    {

        // 代码侧配置：设置名是 UTF-8 字面量，原生只存指针内容副本。
        internal static bool ConfigureSetting(string name, string? value)
        {
            if (NativeDllHandle == IntPtr.Zero || _jobSystem_ConfigureSetting == null) return false;
            IntPtr namePtr = Marshal.StringToCoTaskMemUTF8(name);
            IntPtr valuePtr = value == null ? IntPtr.Zero : Marshal.StringToCoTaskMemUTF8(value);
            try
            {
                return _jobSystem_ConfigureSetting((byte*)namePtr, (byte*)valuePtr) != 0;
            }
            finally
            {
                Marshal.FreeCoTaskMem(namePtr);
                if (valuePtr != IntPtr.Zero) Marshal.FreeCoTaskMem(valuePtr);
            }
        }

        internal static string? GetSettingValue(string name)
        {
            if (NativeDllHandle == IntPtr.Zero || _jobSystem_GetSettingValue == null) return null;
            IntPtr namePtr = Marshal.StringToCoTaskMemUTF8(name);
            try
            {
                byte* raw = _jobSystem_GetSettingValue((byte*)namePtr);
                return raw == null ? null : Marshal.PtrToStringUTF8((IntPtr)raw);
            }
            finally
            {
                Marshal.FreeCoTaskMem(namePtr);
            }
        }
    }
}
