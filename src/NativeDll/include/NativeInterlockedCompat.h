#pragma once

// 跨编译器原子操作宏。MSVC 用 _Interlocked*，其余用 __sync_*（类型泛化，宽度自适配）。
#ifdef _MSC_VER
#include <intrin.h>
#define INTERLOCKED_FETCH_ADD32(ptr, val)       _InterlockedExchangeAdd((volatile long*)(ptr), (long)(val))
#define INTERLOCKED_FETCH_SUB32(ptr, val)       _InterlockedExchangeAdd((volatile long*)(ptr), -(long)(val))
#define INTERLOCKED_EXCHANGE32(ptr, val)        _InterlockedExchange((volatile long*)(ptr), (long)(val))
#define INTERLOCKED_ADD_AND_FETCH32(ptr, val)   (_InterlockedExchangeAdd((volatile long*)(ptr), (long)(val)) + (long)(val))
#define INTERLOCKED_INCREMENT_AND_FETCH32(ptr)  _InterlockedIncrement((volatile long*)(ptr))
#define INTERLOCKED_DECREMENT_AND_FETCH32(ptr)  _InterlockedDecrement((volatile long*)(ptr))
#define INTERLOCKED_COMPARE_EXCHANGE32(ptr, oldVal, newVal) _InterlockedCompareExchange((volatile long*)(ptr), (long)(newVal), (long)(oldVal))
#define INTERLOCKED_FETCH_ADD64(ptr, val)       _InterlockedExchangeAdd64((volatile __int64*)(ptr), (__int64)(val))
#define INTERLOCKED_FETCH_SUB64(ptr, val)       _InterlockedExchangeAdd64((volatile __int64*)(ptr), -(__int64)(val))
#define INTERLOCKED_EXCHANGE64(ptr, val)        _InterlockedExchange64((volatile __int64*)(ptr), (__int64)(val))
#define INTERLOCKED_ADD_AND_FETCH64(ptr, val)   (_InterlockedExchangeAdd64((volatile __int64*)(ptr), (__int64)(val)) + (__int64)(val))
#define INTERLOCKED_INCREMENT_AND_FETCH64(ptr)  _InterlockedIncrement64((volatile __int64*)(ptr))
#define INTERLOCKED_DECREMENT_AND_FETCH64(ptr)  _InterlockedDecrement64((volatile __int64*)(ptr))
#define INTERLOCKED_COMPARE_EXCHANGE64(ptr, oldVal, newVal) _InterlockedCompareExchange64((volatile __int64*)(ptr), (__int64)(newVal), (__int64)(oldVal))
#else
#define INTERLOCKED_FETCH_ADD32(ptr, val) __sync_fetch_and_add((ptr), (val))
#define INTERLOCKED_FETCH_SUB32(ptr, val) __sync_fetch_and_sub((ptr), (val))
#define INTERLOCKED_EXCHANGE32(ptr, val)   __sync_lock_test_and_set((ptr), (val))
#define INTERLOCKED_ADD_AND_FETCH32(ptr, val)   __sync_add_and_fetch((ptr), (val))
#define INTERLOCKED_INCREMENT_AND_FETCH32(ptr)  __sync_add_and_fetch((ptr), 1)
#define INTERLOCKED_DECREMENT_AND_FETCH32(ptr)  __sync_sub_and_fetch((ptr), 1)
#define INTERLOCKED_COMPARE_EXCHANGE32(ptr, oldVal, newVal) __sync_val_compare_and_swap((ptr), (oldVal), (newVal))
#define INTERLOCKED_FETCH_ADD64(ptr, val) __sync_fetch_and_add((ptr), (val))
#define INTERLOCKED_FETCH_SUB64(ptr, val) __sync_fetch_and_sub((ptr), (val))
#define INTERLOCKED_EXCHANGE64(ptr, val)   __sync_lock_test_and_set((ptr), (val))
#define INTERLOCKED_ADD_AND_FETCH64(ptr, val)   __sync_add_and_fetch((ptr), (val))
#define INTERLOCKED_INCREMENT_AND_FETCH64(ptr)  __sync_add_and_fetch((ptr), 1)
#define INTERLOCKED_DECREMENT_AND_FETCH64(ptr)  __sync_sub_and_fetch((ptr), 1)
#define INTERLOCKED_COMPARE_EXCHANGE64(ptr, oldVal, newVal) __sync_val_compare_and_swap((ptr), (oldVal), (newVal))
#endif
