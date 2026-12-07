// NativeContainers.h
#pragma once
#include <algorithm>
#include <cstddef>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <type_traits>

namespace EntJoy {
	namespace Collections {

		// ---------- 分配器枚举（必须与 C# 侧 Allocator 一致） ----------
		enum Allocator {
			Invalid = 0,
			None = 1,
			Temp = 2,
			TempJob = 3,
			Persistent = 4,
		};

		// 原生容器按标签调用托管分配器；回调存储由 NativeDll 共享。
		using PersistentAllocCallback = void* (*)(int32_t size);
		using PersistentFreeCallback  = void  (*)(void* ptr);

		// 本头自足导出宏：NativeContainers.h 会被生成代码（NativeTranspiled）直接 include，
		// 彼处不定义 JOB_API，故不能依赖 Exports.h，需在此声明本地宏按编译方切换导出/导入。
#ifndef ENTJOY_PERSISTENT_ALLOC_API
#if defined(_WIN32)
#ifdef JOB_SYSTEM_EXPORT
#define ENTJOY_PERSISTENT_ALLOC_API extern "C" __declspec(dllexport)
#else
#define ENTJOY_PERSISTENT_ALLOC_API extern "C" __declspec(dllimport)
#endif
#else
#define ENTJOY_PERSISTENT_ALLOC_API extern "C"
#endif
#endif

		// 回调表由 NativeDll 持有，生成的 DLL 通过导出函数访问同一份表。
		ENTJOY_PERSISTENT_ALLOC_API PersistentAllocCallback EntJoy_GetAllocatorAlloc(int32_t label);
		ENTJOY_PERSISTENT_ALLOC_API PersistentFreeCallback EntJoy_GetAllocatorFree(int32_t label);

		// ---------- 原子安全句柄（布局与 C# AtomicSafetyHandle 一致） ----------
		struct AtomicSafetyHandle {
			int32_t index;
			int32_t version;
		};

		// ---------- 清理选项 ----------
		enum NativeArrayOptions {
			ClearMemory = 0,
			UninitializedMemory = 1
		};

		// ========== NativeArray ==========
		// 内存布局与 C# 侧 EntJoy.Collections.NativeArray<T> 完全一致。
		enum class NativeArrayState : uint8_t {
			Disposed = 0,
			Owner = 1,
			View = 2,
			External = 3,
			BorrowedRead = 4,
			BorrowedWrite = 5,
			LegacyView = 6,
		};

		template<typename T>
		struct NativeArray {
			void* m_Buffer = nullptr;               // 对应 C# 的 void* _buffer
			int32_t m_Length = 0;                   // 对应 int _length
			Allocator m_Allocator = Allocator::Invalid;
			AtomicSafetyHandle m_Safety{ 0, 0 };    // 对应 AtomicSafetyHandle _safety
			NativeArrayState m_State = NativeArrayState::Disposed;
			uint32_t m_BufferVersion = 0;

			static_assert(sizeof(void*) == 8, "NativeArray ABI requires 64-bit pointers.");
			static_assert(sizeof(AtomicSafetyHandle) == 8, "AtomicSafetyHandle layout drift.");
			
			T* data() const { return static_cast<T*>(m_Buffer); }
			T* GetUnsafePtr() const { return static_cast<T*>(m_Buffer); }
			int32_t length() const { return m_Length; }

			T& operator[](int32_t index) { return data()[index]; }
			const T& operator[](int32_t index) const { return data()[index]; }
		};
		static_assert(sizeof(NativeArray<int>) == 32, "NativeArray layout drift.");
		static_assert(offsetof(NativeArray<int>, m_State) == 24, "NativeArray state offset drift.");
		static_assert(offsetof(NativeArray<int>, m_BufferVersion) == 28, "NativeArray version offset drift.");

		// 本地原生代码与托管边界之间的只读+长度描述；不含分配器/安全句柄，不伪装成可索引容器。
		template<typename T>
		struct NativeArrayView {
			T* Data = nullptr;
			int32_t Length = 0;
		};
		static_assert(sizeof(NativeArrayView<int>) == 16, "NativeArrayView layout drift.");

		// ========== UnsafeList ==========
		// 非托管堆上的实际列表数据，C# 侧 NativeList<T> 持有 UnsafeList<T>* _listData
		template<typename T>
		struct UnsafeList {
			T* Ptr;                       // 数据缓冲区指针
			int32_t Length;               // 当前元素个数
			int32_t Capacity;             // 容量
			EntJoy::Collections::Allocator Allocator; // 分配器类型
			uint32_t BufferVersion = 1;

			// 辅助方法
			T* data() const { return Ptr; }
			int32_t length() const { return Length; }
			int32_t capacity() const { return Capacity; }
			T* GetUnsafePtr() const { return Ptr; }

			T& operator[](int32_t index) { return Ptr[index]; }
			const T& operator[](int32_t index) const { return Ptr[index]; }

			// 扩容方法，与 C# 侧 UnsafeList<T>.Resize 行为一致
			void Resize(int32_t newSize, NativeArrayOptions options = NativeArrayOptions::ClearMemory) {
				if (newSize < 0) return;
				if (newSize > Capacity) {
					EnsureCapacity(newSize);
				}
				if (newSize > Capacity) return;
				if (newSize > Length && options == NativeArrayOptions::ClearMemory && Ptr) {
					size_t clearBytes = static_cast<size_t>(newSize - Length) * sizeof(T);
					uint8_t* start = reinterpret_cast<uint8_t*>(Ptr + Length);
					for (size_t i = 0; i < clearBytes; ++i) start[i] = 0;
				}
				Length = newSize;
			}

			// 确保容量
			void EnsureCapacity(int32_t minCapacity) {
				static_assert(alignof(T) <= alignof(void*), "The shared allocator guarantees pointer alignment.");
				if (minCapacity < 0 || Capacity >= minCapacity) return;
				constexpr int32_t maxCapacity = INT32_MAX / sizeof(T);
				if (minCapacity > maxCapacity) return;
				int32_t newCapacity = static_cast<int32_t>(std::min<int64_t>(maxCapacity,
					std::max<int64_t>(4, std::max<int64_t>(minCapacity, 2LL * Capacity))));
				PersistentAllocCallback alloc = EntJoy_GetAllocatorAlloc(Allocator);
				PersistentFreeCallback fre = EntJoy_GetAllocatorFree(Allocator);
				if (!alloc || !fre) std::abort();
				T* newPtr = static_cast<T*>(alloc(static_cast<int32_t>(static_cast<size_t>(newCapacity) * sizeof(T))));
				if (!newPtr) return;  // 分配失败时保持原状
				if (Ptr) {
					for (int32_t i = 0; i < Length; ++i) {
						newPtr[i] = Ptr[i];
					}
					fre(Ptr);
				}
				Ptr = newPtr;
				Capacity = newCapacity;
				++BufferVersion;
			}

			// 添加元素（内部调用 EnsureCapacity）
			void Add(T value) {
				if (Length >= INT32_MAX) return;  // 防止 Length+1 溢出
				EnsureCapacity(Length + 1);
				if (Length >= Capacity) return;
				Ptr[Length++] = value;
			}

			// 释放内部缓冲区
			void Dispose() {
				if (Ptr) {
					PersistentFreeCallback fre = EntJoy_GetAllocatorFree(Allocator);
					if (!fre) std::abort();
					fre(Ptr);
					Ptr = nullptr;
					Length = 0;
					Capacity = 0;
					++BufferVersion;
				}
			}
		};

		// The ISPC view reads the live header so aliases observe growth immediately.
		template<typename View, typename T>
		View MakeIspcListView(UnsafeList<T>* list) {
			using Header = std::remove_pointer_t<decltype(View::Header)>;
			static_assert(offsetof(Header, Data) == offsetof(UnsafeList<T>, Ptr));
			static_assert(offsetof(Header, Length) == offsetof(UnsafeList<T>, Length));
			static_assert(offsetof(Header, Capacity) == offsetof(UnsafeList<T>, Capacity));
			return { reinterpret_cast<Header*>(list), [](Header* header, int32_t length, bool clear) {
				reinterpret_cast<UnsafeList<T>*>(header)->Resize(length, clear ? ClearMemory : UninitializedMemory);
			} };
		}

		// ========== NativeList ==========
		// 与 C# 侧 NativeList<T> 布局一致，包装 UnsafeList<T>*
		template<typename T>
		struct NativeList {
			UnsafeList<T>* m_ListData;    // 指向非托管堆上的 UnsafeList
			AtomicSafetyHandle m_Safety;

			// 便捷访问（直接操作 UnsafeList）
			UnsafeList<T>* operator->() const { return m_ListData; }
			UnsafeList<T>& operator*() const { return *m_ListData; }

			T* data() const { return m_ListData ? m_ListData->Ptr : nullptr; }
			T* GetUnsafePtr() const { return m_ListData ? m_ListData->Ptr : nullptr; }

			int32_t length() const { return m_ListData ? m_ListData->Length : 0; }
			int32_t capacity() const { return m_ListData ? m_ListData->Capacity : 0; }

			T& operator[](int32_t index) { return (*m_ListData)[index]; }
			const T& operator[](int32_t index) const { return (*m_ListData)[index]; }

			// 直接代理 UnsafeList 的方法
			void Resize(int32_t newSize, NativeArrayOptions options = NativeArrayOptions::ClearMemory) {
				if (m_ListData) m_ListData->Resize(newSize, options);
			}

			void Add(const T& value) {
				if (m_ListData) m_ListData->Add(value);
			}

			void EnsureCapacity(int32_t minCapacity) {
				if (m_ListData) m_ListData->EnsureCapacity(minCapacity);
			}

			// 注意：在 Job 场景中，通常直接传递 m_ListData 指针，因此 C++ 函数应接收 UnsafeList<T>*
		};

	} // namespace Collections
} // namespace EntJoy

// 全局别名（便于使用）
using EntJoy::Collections::NativeArray;
using EntJoy::Collections::NativeList;
using EntJoy::Collections::UnsafeList;
using EntJoy::Collections::Allocator;
using EntJoy::Collections::AtomicSafetyHandle;
using EntJoy::Collections::NativeArrayOptions;
