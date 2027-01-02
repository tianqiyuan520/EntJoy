; Unshipped analyzer release
; https://github.com/dotnet/roslyn-analyzers/blob/main/src/Microsoft.CodeAnalysis.Analyzers/ReleaseTrackingAnalyzers.Help.md

### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|-------
NT001 | NativeTranspiler | Error | Invalid return type
NT002 | NativeTranspiler | Error | Invalid parameter type
NT003 | NativeTranspiler | Error | Invalid local variable type
NT004 | NativeTranspiler | Error | Disallowed method call
NT005 | NativeTranspiler | Error | Managed object creation
NT006 | NativeTranspiler | Error | Reference type usage
NT007 | NativeTranspiler | Error | Invalid Job type
NT008 | NativeTranspiler | Error | Missing Job interface
NT009 | NativeTranspiler | Error | Invalid Job field
NT010 | NativeTranspiler | Error | Missing Execute method
NT012 | NativeTranspiler | Error | Disallowed chunk data access
NT013 | NativeTranspiler | Error | Invalid IJobEntity
NT014 | NativeTranspiler | Error | Managed shared component access
NT015 | NativeTranspiler | Error | Managed event type
NT016 | NativeTranspiler | Error | Unsupported native layout
NT017 | NativeTranspiler | Error | Multi-relation access in native job
NT019 | NativeTranspiler | Error | AutoSIMD requires Cpp backend
NT020 | NativeTranspiler | Error | MathPrecision requires Cpp backend
NT021 | NativeTranspiler | Error | CppMathLib requires Cpp backend
NT022 | NativeTranspiler | Error | UseISPC_MT requires Ispc backend
NT025 | NativeTranspiler | Error | IJobParallelForBatch requires the Cpp backend without AutoSIMD
NT026 | NativeTranspiler | Error | NativeTranspiler generator crashed
NT027 | NativeTranspiler | Error | ref local element type cannot be resolved
NT028 | NativeTranspiler | Warning | Bindings generated without some jobs
NT029 | NativeTranspiler | Error | ECS required but not referenced
NT030 | NativeTranspiler | Warning | Generated bindings couple to EntJoy.ECS
NT031 | NativeTranspiler | Error | AutoSIMD cannot vectorize this job shape
NT032 | NativeTranspiler | Warning | Managed jobs inventory
NT034 | NativeTranspiler | Error | Execute requires a block body
NT035 | NativeTranspiler | Error | Unsupported ISPC syntax
NT036 | NativeTranspiler | Error | Relationship columns are read-only
NT037 | NativeTranspiler | Error | IJobEntity does not support UseISPC_MT
NT038 | NativeTranspiler | Error | IJobChunk does not support UseISPC_MT
NT039 | NativeTranspiler | Error | Ambiguous Execute overload
NT040 | NativeTranspiler | Error | Job instance properties are not supported
NT041 | NativeTranspiler | Error | NativeReference writes are not supported in native job
NT043 | NativeTranspiler | Error | Unsupported NativeHashMap operation in native job
NT045 | NativeTranspiler | Error | Unsupported NativeHashSet operation in native job
NT047 | NativeTranspiler | Error | Unsupported NativeQueue operation in native job
NT048 | NativeTranspiler | Error | Unsupported NativeList operation in native job
NT049 | NativeTranspiler | Error | Unsupported container ABI shape
NT050 | NativeTranspiler | Error | SendEvent requires an IJobChunk job
NT051 | NativeTranspiler | Error | UnsafeList is not supported in native jobs
