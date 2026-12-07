using System;
using EntJoy.Collections;
using Xunit;

namespace EntJoy.ECS.Tests
{
    public unsafe class NativeViewTokenTests
    {
        [Fact]
        public void BorrowToken_ControlsAccessAndLifetime()
        {
            int value = 42;
            var token = NativeViewToken.Create();
            var readWrite = NativeArray<int>.Borrow(&value, 1, token);
            var readOnly = NativeArray<int>.Borrow(&value, 1, token, NativeArrayAccess.Read);
            var raw = NativeArray<int>.FromRawPointer(&value, 1);
            var legacy = NativeArray<int>.CreateView(&value, 1);

            Assert.True(readWrite.IsCreated);
            Assert.True(readWrite.IsTracked);
            Assert.Equal(NativeArrayAccess.ReadWrite, readWrite.Access);
            Assert.Equal(NativeArrayAccess.Read, readOnly.Access);
            Assert.Equal(NativeArrayAccess.PointerOnly, raw.Access);
            Assert.False(raw.IsTracked);
            Assert.False(legacy.IsTracked);
            Assert.Throws<InvalidOperationException>(() => readOnly[0] = 1);

            readWrite[0] = 7;
            Assert.Equal(7, value);

            token.Dispose();
            Assert.False(readWrite.IsCreated);
            Assert.False(readOnly.IsCreated);
            Assert.Throws<ObjectDisposedException>(() => _ = readWrite[0]);
            Assert.Throws<ObjectDisposedException>(() => _ = readOnly[0]);
            Assert.True(raw.IsCreated);
            raw.Dispose();
            Assert.False(raw.IsCreated);
            legacy.Dispose();
        }

        [Fact]
        public void TokenCopies_SlotReuseAndReadOnly_DriveTheSameLifetime()
        {
            int value = 5;
            var token = NativeViewToken.Create();
            var copy = token;
            var readWrite = NativeArray<int>.Borrow(&value, 1, token);
            var readOnly = readWrite.AsReadOnly();

            token.Dispose();
            Assert.False(copy.IsAlive);
            Assert.False(readWrite.IsCreated);
            copy.Dispose();
            copy.Dispose();

            var reused = NativeViewToken.Create();
            Assert.True(reused.IsAlive);
            Assert.False(readWrite.IsCreated);
            Assert.Throws<ObjectDisposedException>(() => _ = readWrite[0]);
            Assert.Throws<ObjectDisposedException>(() => _ = readOnly[0]);
            var fresh = NativeArray<int>.Borrow(&value, 1, reused, NativeArrayAccess.Read);
            Assert.Equal(5, fresh[0]);
            Assert.Equal(NativeArrayAccess.Read, fresh.Access);
            reused.Dispose();
            Assert.False(fresh.IsCreated);
        }
    }
}
