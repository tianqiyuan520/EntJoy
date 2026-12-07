using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace EntJoy.ECS
{
    public unsafe sealed partial class Archetype : IDisposable
    {
        /// <summary>检查当前 Archetype 是否包含指定组件。</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool HasComponent(ComponentType componentType)
        {
            return TryGetComponentTypeIndex(componentType, out _);
        }

        /// <summary>清除所有 Chunk 的实体变更标记（帧末调用）。</summary>
        public void ClearAllChangedBitMasks()
        {
            foreach (var chunk in _chunkList)
            {
                chunk.ClearChangedBitMask();
            }
        }

        /// <summary>
        /// 清空全部实体与 Chunk（配合 <c>EntityManager.DestroyAllInArchetype</c>）：不做逐实体移除，
        /// 只析构组件值后整批释放 slab，代价 O(Chunk 数)。
        /// 含关系列的 Archetype 不能用本方法，反向索引需要逐实体清理。
        /// </summary>
        public void ClearAllEntities()
        {
            // 直接清空也要等在飞作业结束，否则释放的 slab 仍被作业写入。
            Owner?.CompleteActiveJobs();
            if (_chunkList.Count != 0) ReleaseChunks(errors: null);
            EntityCount = 0;
        }

        public void Dispose()
        {
            if (_disposed) return;
            // 直接销毁原型也要等在飞作业结束：块内存马上归还，而作业可能仍在写它。
            Owner?.CompleteActiveJobs();
            _disposed = true;
            var errors = new List<Exception>();
            ReleaseChunks(errors);
            if (_chunkOffsetsNative != null)
            {
                NativeLocateStorage.Free(_chunkOffsetsNative);
                _chunkOffsetsNative = null;
            }
            GC.SuppressFinalize(this);
            if (errors.Count > 0) throw new AggregateException("Archetype disposal failed.", errors);
        }

        private void ReleaseChunks(List<Exception> errors)
        {
            DestroyAllEntityComponents(errors);
            InvalidateAllChunkViews();
            foreach (var slab in _slabs)
            {
                try { ChunkMemoryPool.Free(slab.RawPtr, slab.Bytes); }
                catch (Exception ex) { errors?.Add(ex); }
            }
            _slabs.Clear();
            _freeChunks.Clear();
            _chunkList.Clear();
            ResetChunkRoomSearch();
            _currentSlab = null;
            _currentSlabOffset = 0;
        }

        /// <summary>销毁所有存活实体的生命周期组件（Dispose 前调用，无 hook 组件时 no-op）。</summary>
        private unsafe void DestroyAllEntityComponents(List<Exception> errors)
        {
            if (!HasDisposableComponents) return;
            var types = Types;
            foreach (var chunk in _chunkList)
            {
                int count = chunk.EntityCount;
                for (int slot = 0; slot < count; slot++)
                {
                    for (int i = 0; i < ComponentCount; i++)
                    {
                        if (!types[i].IsDisposable) continue;
                        byte* ptr = (byte*)chunk.GetComponentArrayPointer(i) + slot * types[i].Size;
                        try { ComponentTypeManager.DestroyComponentValue(types[i], ptr); }
                        catch (Exception ex) { errors?.Add(ex); }
                    }
                }
            }
        }

        ~Archetype()
        {
            try { Dispose(); }
            catch { }
        }

    }
}
