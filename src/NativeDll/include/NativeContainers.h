// NativeContainers.h
#pragma once
#include <algorithm>
#include <cstddef>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <cstring>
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
		// 分配回调接收字节数与元素对齐（alignof(T)）并写出 owner token；释放回调回传同一 token。
		using PersistentAllocCallback = void* (*)(int32_t size, int32_t alignment, uint64_t* outOwnerToken);
		using PersistentFreeCallback  = void  (*)(void* ptr, uint64_t ownerToken);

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
			uint64_t AllocationToken = 0; // 分配器 owner token；Temp 分配为 0

			// 辅助方法
			T* data() const { return Ptr; }
			int32_t length() const { return Length; }
			int32_t capacity() const { return Capacity; }
			T* GetUnsafePtr() const { return Ptr; }

			T& operator[](int32_t index) { return Ptr[index]; }
			const T& operator[](int32_t index) const { return Ptr[index]; }

			// 托管异常不能穿越原生 ABI；违反契约、溢出或分配失败直接终止进程，禁止静默改动。
			[[noreturn]] static void FailFast() { std::abort(); }

			int32_t MaxCapacity() const { return INT32_MAX / static_cast<int32_t>(sizeof(T)); }

			// 扩容公式与 C# UnsafeList<T>.EnsureCapacity 一致；失败时进程终止，原缓冲区不被释放。
			void EnsureCapacity(int32_t minCapacity) {
				if (minCapacity < 0) FailFast();
				if (Capacity >= minCapacity) return;
				const int32_t maxCapacity = MaxCapacity();
				if (minCapacity > maxCapacity) FailFast();
				int64_t desired = std::max<int64_t>(4, std::max<int64_t>(minCapacity, 2LL * Capacity));
				int32_t newCapacity = static_cast<int32_t>(std::min<int64_t>(maxCapacity, desired));
				size_t bytes = static_cast<size_t>(newCapacity) * sizeof(T);
				if (bytes > static_cast<size_t>(INT32_MAX)) FailFast();
				PersistentAllocCallback alloc = EntJoy_GetAllocatorAlloc(Allocator);
				PersistentFreeCallback fre = EntJoy_GetAllocatorFree(Allocator);
				if (!alloc || !fre) FailFast();
				constexpr int32_t alignment = static_cast<int32_t>(alignof(T));
				uint64_t newToken = 0;
				T* newPtr = static_cast<T*>(alloc(static_cast<int32_t>(bytes), alignment, &newToken));
				if (!newPtr ||
					reinterpret_cast<uintptr_t>(newPtr) % static_cast<uintptr_t>(alignof(T)) != 0)
					FailFast();
				if (Ptr) {
					if (Length > 0) std::memcpy(newPtr, Ptr, static_cast<size_t>(Length) * sizeof(T));
					fre(Ptr, AllocationToken);
				}
				Ptr = newPtr;
				Capacity = newCapacity;
				AllocationToken = newToken;
				++BufferVersion;
			}

			void SetCapacity(int32_t newCapacity) {
				if (newCapacity < 0 || newCapacity < Length) FailFast();
				if (newCapacity == 0) { Dispose(); return; }
				if (static_cast<size_t>(newCapacity) > static_cast<size_t>(MaxCapacity())) FailFast();
				size_t bytes = static_cast<size_t>(newCapacity) * sizeof(T);
				PersistentAllocCallback alloc = EntJoy_GetAllocatorAlloc(Allocator);
				PersistentFreeCallback fre = EntJoy_GetAllocatorFree(Allocator);
				if (!alloc || !fre) FailFast();
				constexpr int32_t alignment = static_cast<int32_t>(alignof(T));
				uint64_t newToken = 0;
				T* newPtr = static_cast<T*>(alloc(static_cast<int32_t>(bytes), alignment, &newToken));
				if (!newPtr ||
					reinterpret_cast<uintptr_t>(newPtr) % static_cast<uintptr_t>(alignof(T)) != 0)
					FailFast();
				if (Ptr) {
					if (Length > 0) std::memcpy(newPtr, Ptr, static_cast<size_t>(Length) * sizeof(T));
					fre(Ptr, AllocationToken);
				}
				Ptr = newPtr;
				Capacity = newCapacity;
				AllocationToken = newToken;
				++BufferVersion;
			}

			// 与 C# UnsafeList<T>.Resize 相同：扩容才改变 BufferVersion，Clear 不失效视图。
			void Resize(int32_t newSize, NativeArrayOptions options = NativeArrayOptions::ClearMemory) {
				if (newSize < 0) FailFast();
				if (newSize > Capacity) {
					EnsureCapacity(newSize);
				}
				if (newSize > Length && options == NativeArrayOptions::ClearMemory && Ptr) {
					std::memset(Ptr + Length, 0, static_cast<size_t>(newSize - Length) * sizeof(T));
				}
				Length = newSize;
			}

			// 添加元素；长度溢出、扩容失败均终止进程，不留下部分提交。
			void Add(T value) {
				if (Length < 0 || Length == INT32_MAX) FailFast();
				EnsureCapacity(Length + 1);
				Ptr[Length++] = value;
			}

			void Insert(int32_t index, T value) {
				if (index < 0 || index > Length) FailFast();
				if (Length == INT32_MAX) FailFast();
				EnsureCapacity(Length + 1);
				int32_t elementsToMove = Length - index;
				if (elementsToMove > 0) {
					std::memmove(Ptr + index + 1, Ptr + index,
						static_cast<size_t>(elementsToMove) * sizeof(T));
				}
				Ptr[index] = value;
				++Length;
			}

			void RemoveAt(int32_t index) {
				if (index < 0 || index >= Length) FailFast();
				--Length;
				int32_t elementsToMove = Length - index;
				if (elementsToMove > 0) {
					std::memmove(Ptr + index, Ptr + index + 1,
						static_cast<size_t>(elementsToMove) * sizeof(T));
				}
			}

			void RemoveAtSwapBack(int32_t index) {
				if (index < 0 || index >= Length) FailFast();
				--Length;
				if (index < Length) Ptr[index] = Ptr[Length];
			}

			void Clear() { Length = 0; }

			void TrimExcess() {
				if (Length < Capacity) SetCapacity(Length);
			}

			void Dispose() {
				if (Ptr) {
					PersistentFreeCallback fre = EntJoy_GetAllocatorFree(Allocator);
					if (!fre) FailFast();
					fre(Ptr, AllocationToken);
					Ptr = nullptr;
					Length = 0;
					Capacity = 0;
					AllocationToken = 0;
					++BufferVersion;
				}
			}
		};
		static_assert(sizeof(UnsafeList<int>) == 32, "UnsafeList layout drift.");
		static_assert(offsetof(UnsafeList<int>, Length) == 8, "UnsafeList length offset drift.");
		static_assert(offsetof(UnsafeList<int>, Capacity) == 12, "UnsafeList capacity offset drift.");
		static_assert(offsetof(UnsafeList<int>, Allocator) == 16, "UnsafeList allocator offset drift.");
		static_assert(offsetof(UnsafeList<int>, BufferVersion) == 20, "UnsafeList version offset drift.");
		static_assert(offsetof(UnsafeList<int>, AllocationToken) == 24, "UnsafeList allocation token offset drift.");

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
				if (!m_ListData) UnsafeList<T>::FailFast();
				m_ListData->Resize(newSize, options);
			}

			void Add(const T& value) {
				if (!m_ListData) UnsafeList<T>::FailFast();
				m_ListData->Add(value);
			}

			void Insert(int32_t index, T value) {
				if (!m_ListData) UnsafeList<T>::FailFast();
				m_ListData->Insert(index, value);
			}

			void RemoveAt(int32_t index) {
				if (!m_ListData) UnsafeList<T>::FailFast();
				m_ListData->RemoveAt(index);
			}

			void RemoveAtSwapBack(int32_t index) {
				if (!m_ListData) UnsafeList<T>::FailFast();
				m_ListData->RemoveAtSwapBack(index);
			}

			void Clear() {
				if (!m_ListData) UnsafeList<T>::FailFast();
				m_ListData->Clear();
			}

			void TrimExcess() {
				if (!m_ListData) UnsafeList<T>::FailFast();
				m_ListData->TrimExcess();
			}

			void EnsureCapacity(int32_t minCapacity) {
				if (!m_ListData) UnsafeList<T>::FailFast();
				m_ListData->EnsureCapacity(minCapacity);
			}

			// 注意：在 Job 场景中，通常直接传递 m_ListData 指针，因此 C++ 函数应接收 UnsafeList<T>*
		};

		// ========== NativeHashMap read-only view ==========
		// Entry layout mirrors C# NativeHashMap<K,V>.Entry; view occupies the same 32-byte job field slot.
		template<typename K, typename V>
		struct NativeHashMapEntry {
			K Key;
			V Value;
			uint32_t Hash;
			uint8_t State; // 0 = empty, 1 = occupied, 2 = tombstone
		};

		template<typename K, typename V>
		struct NativeHashMapView {
			const NativeHashMapEntry<K,V>* Entries;
			int32_t Capacity;
			int32_t Count;
			char __nativePadding[16];

			static uint32_t HashKey(const K& key) {
				const uint8_t* bytes = reinterpret_cast<const uint8_t*>(&key);
				uint32_t hash = 2166136261u;
				for (size_t i = 0; i < sizeof(K); ++i) {
					hash ^= bytes[i];
					hash *= 16777619u;
				}
				return hash;
			}

			static bool KeysEqual(const K& left, const K& right) {
				const uint8_t* a = reinterpret_cast<const uint8_t*>(&left);
				const uint8_t* b = reinterpret_cast<const uint8_t*>(&right);
				for (size_t i = 0; i < sizeof(K); ++i)
					if (a[i] != b[i]) return false;
				return true;
			}

			int32_t FindIndex(const K& key) const {
				if (Capacity <= 0 || Entries == nullptr) return -1;
				uint32_t hash = HashKey(key);
				int32_t mask = Capacity - 1;
				int32_t index = static_cast<int32_t>(hash) & mask;
				for (int32_t step = 0; step < Capacity; ++step) {
					const NativeHashMapEntry<K,V>& entry = Entries[index];
					if (entry.State == 0) return -1;
					if (entry.State == 1 && entry.Hash == hash && KeysEqual(entry.Key, key))
						return index;
					index = (index + 1) & mask;
				}
				return -1;
			}

			bool TryGetValue(const K& key, V& value) const {
				int32_t index = FindIndex(key);
				if (index < 0) return false;
				value = Entries[index].Value;
				return true;
			}

			bool ContainsKey(const K& key) const {
				return FindIndex(key) >= 0;
			}

			bool Contains(const K& key) const {
				return FindIndex(key) >= 0;
			}
		};
		using NativeHashMapEntryInt = NativeHashMapEntry<int, int>;
		using NativeHashMapViewInt = NativeHashMapView<int, int>;
		static_assert(sizeof(NativeHashMapEntryInt) == 16, "NativeHashMapEntry<int,int> layout drift.");
		static_assert(offsetof(NativeHashMapEntryInt, State) == 12, "NativeHashMapEntry<int,int> state offset drift.");
		static_assert(sizeof(NativeHashMapViewInt) == 32, "NativeHashMapView layout drift.");
		static_assert(offsetof(NativeHashMapViewInt, Capacity) == 8 && offsetof(NativeHashMapViewInt, Count) == 12,
			"NativeHashMapView field offset drift.");
		template<typename K>
		using NativeHashSetView = NativeHashMapView<K, uint8_t>;
		static_assert(sizeof(NativeHashSetView<int>) == 32, "NativeHashSetView layout drift.");

		// 托管容器的 _header 在偏移 0 指向 Control；Control 首字段为 NativeArray<Entry>（32 字节），随后 Capacity@32、Count@36。
		template<typename K, typename V>
		NativeHashMapView<K, V> MakeNativeHashMapViewFromManaged(const void* managed) {
			NativeHashMapView<K, V> view{};
			if (managed == nullptr) return view;
			const uint8_t* control = *reinterpret_cast<const uint8_t* const*>(managed);
			if (control == nullptr) return view;
			view.Entries = *reinterpret_cast<const NativeHashMapEntry<K, V>* const*>(control);
			view.Capacity = *reinterpret_cast<const int32_t*>(control + 32);
			view.Count = *reinterpret_cast<const int32_t*>(control + 36);
			return view;
		}

		template<typename T>
		NativeHashSetView<T> MakeNativeHashSetViewFromManaged(const void* managed) {
			return MakeNativeHashMapViewFromManaged<T, uint8_t>(managed);
		}

		// 只读队列视图：直接复用托管队列的 NativeArray 头指针布局；不提供入队、出队、扩容或释放。
		template<typename T>
		struct NativeQueueControl {
			NativeArray<T> Buffer;
			int32_t Head;
			int32_t Tail;
			int32_t Count;
		};
		static_assert(sizeof(NativeQueueControl<int>) == 48, "NativeQueueControl layout drift.");
		static_assert(offsetof(NativeQueueControl<int>, Head) == 32, "NativeQueueControl head offset drift.");
		static_assert(offsetof(NativeQueueControl<int>, Tail) == 36, "NativeQueueControl tail offset drift.");
		static_assert(offsetof(NativeQueueControl<int>, Count) == 40, "NativeQueueControl count offset drift.");

		template<typename T>
		struct NativeQueueReadOnlyView {
			NativeArray<NativeQueueControl<T>> m_Header;

			const NativeQueueControl<T>* Control() const {
				if (m_Header.m_Buffer == nullptr || m_Header.m_Length <= 0) return nullptr;
				return static_cast<const NativeQueueControl<T>*>(m_Header.m_Buffer);
			}
			int32_t Count() const {
				const NativeQueueControl<T>* control = Control();
				return control != nullptr ? control->Count : 0;
			}
			int32_t Capacity() const {
				const NativeQueueControl<T>* control = Control();
				return control != nullptr ? control->Buffer.m_Length : 0;
			}
			bool IsCreated() const { return m_Header.m_Length > 0 && m_Header.m_Buffer != nullptr; }
			bool IsEmpty() const { return Count() == 0; }
			bool TryPeek(T& item) const {
				const NativeQueueControl<T>* control = Control();
				if (control == nullptr || control->Count <= 0 || control->Buffer.m_Buffer == nullptr) return false;
				int32_t capacity = control->Buffer.m_Length;
				if (capacity <= 0 || (capacity & (capacity - 1)) != 0) return false;
				if (control->Head < 0 || control->Head >= capacity) return false;
				item = static_cast<const T*>(control->Buffer.m_Buffer)[control->Head];
				return true;
			}
		};
		static_assert(sizeof(NativeQueueReadOnlyView<int>) == 32, "NativeQueueReadOnlyView layout drift.");

		template<typename T>
		NativeQueueReadOnlyView<T> MakeNativeQueueViewFromManaged(const void* managed) {
			NativeQueueReadOnlyView<T> view{};
			if (managed != nullptr)
				std::memcpy(&view.m_Header, managed, sizeof(view.m_Header));
			return view;
		}

		template<typename T>
		struct NativeRingQueueControl {
			NativeArray<T> Buffer;
			int64_t Head;
			int64_t Tail;
		};
		static_assert(sizeof(NativeRingQueueControl<int>) == 48, "NativeRingQueueControl layout drift.");
		static_assert(offsetof(NativeRingQueueControl<int>, Head) == 32, "NativeRingQueueControl head offset drift.");
		static_assert(offsetof(NativeRingQueueControl<int>, Tail) == 40, "NativeRingQueueControl tail offset drift.");

		template<typename T>
		struct NativeRingQueueReadOnlyView {
			NativeArray<NativeRingQueueControl<T>> m_Header;

			const NativeRingQueueControl<T>* Control() const {
				if (m_Header.m_Buffer == nullptr || m_Header.m_Length <= 0) return nullptr;
				return static_cast<const NativeRingQueueControl<T>*>(m_Header.m_Buffer);
			}
			int32_t Capacity() const {
				const NativeRingQueueControl<T>* control = Control();
				return control != nullptr ? control->Buffer.m_Length : 0;
			}
			int32_t Count() const {
				const NativeRingQueueControl<T>* control = Control();
				if (control == nullptr) return 0;
				int64_t count = control->Tail - control->Head;
				if (count <= 0) return 0;
				return count > control->Buffer.m_Length ? control->Buffer.m_Length : static_cast<int32_t>(count);
			}
			bool IsCreated() const { return m_Header.m_Length > 0 && m_Header.m_Buffer != nullptr; }
			bool IsEmpty() const {
				const NativeRingQueueControl<T>* control = Control();
				return control == nullptr || control->Tail == control->Head;
			}
			bool IsFull() const {
				int32_t capacity = Capacity();
				return capacity > 0 && Count() == capacity;
			}
			bool TryPeek(T& item) const {
				const NativeRingQueueControl<T>* control = Control();
				if (control == nullptr || control->Head == control->Tail || control->Buffer.m_Buffer == nullptr) return false;
				int32_t capacity = control->Buffer.m_Length;
				if (capacity <= 0 || control->Head < 0) return false;
				uint64_t index = static_cast<uint64_t>(control->Head) % static_cast<uint64_t>(capacity);
				item = static_cast<const T*>(control->Buffer.m_Buffer)[index];
				return true;
			}
		};
		static_assert(sizeof(NativeRingQueueReadOnlyView<int>) == 32, "NativeRingQueueReadOnlyView layout drift.");

		template<typename T>
		NativeRingQueueReadOnlyView<T> MakeNativeRingQueueViewFromManaged(const void* managed) {
			NativeRingQueueReadOnlyView<T> view{};
			if (managed != nullptr)
				std::memcpy(&view.m_Header, managed, sizeof(view.m_Header));
			return view;
		}

	} // namespace Collections
} // namespace EntJoy

// 全局别名（便于使用）
using EntJoy::Collections::NativeArray;
using EntJoy::Collections::NativeList;
using EntJoy::Collections::UnsafeList;
using EntJoy::Collections::Allocator;
using EntJoy::Collections::AtomicSafetyHandle;
using EntJoy::Collections::NativeArrayOptions;
