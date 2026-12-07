using System;

namespace EntJoy.Collections
{
    /// <summary>外借 NativeArray 的访问能力。</summary>
    public enum NativeArrayAccess : byte
    {
        None = 0,
        PointerOnly = 1,
        Read = 2,
        ReadWrite = 3,
    }

    /// <summary>
    /// 外部内存所有者的生命周期凭证。Create 分配一个安全槽位；Dispose 只撤销凭证，
    /// 不释放外部内存。由该凭证 Borrow 出的视图在凭证失效后统一失效。
    /// </summary>
    public struct NativeViewToken : IDisposable
    {
        private AtomicSafetyHandle _safety;

        public static NativeViewToken Create() => new() { _safety = SafetyHandleManager.Allocate() };

        public bool IsAlive => SafetyHandleManager.IsLive(_safety);

        public void Dispose() => SafetyHandleManager.Release(ref _safety);

        internal AtomicSafetyHandle Handle => _safety;
    }
}
