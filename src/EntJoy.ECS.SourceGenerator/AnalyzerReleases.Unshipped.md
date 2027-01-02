; Unshipped analyzer release
; https://github.com/dotnet/roslyn-analyzers/blob/main/src/Microsoft.CodeAnalysis.Analyzers/ReleaseTrackingAnalyzers.Help.md

### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|-------
EJ2001 | EntJoy.ECS.SourceGenerator | Error | Type marked with [ECSComponent] must be a partial struct
EJ2002 | EntJoy.ECS.SourceGenerator | Error | Component contains managed reference field (not blittable)
EJ2003 | EntJoy.ECS.SourceGenerator | Error | [ECSComponent] cannot be applied to generic struct
EJ2011 | EntJoy.ECS.SourceGenerator | Error | [Reactive] handler must define a static Execute method
EJ2012 | EntJoy.ECS.SourceGenerator | Error | [Reactive] Execute must have the signature (in ReadOnlySpan<Entity>, in ReadOnlySpan<TComponent>)
EJ2021 | EntJoy.ECS.SourceGenerator | Error | Relationship parameters must be passed by value or in
EJ2022 | EntJoy.ECS.SourceGenerator | Error | Read-only parameters must not be written inside Execute
EJ2023 | EntJoy.ECS.SourceGenerator | Error | IJobEntity must not be generic
EJ2031 | EntJoy.ECS.SourceGenerator | Error | [ECSComponentLifecycle] requires a partial struct
EJ2032 | EntJoy.ECS.SourceGenerator | Error | [ECSComponentLifecycle] requires a supported unmanaged component
EJ2033 | EntJoy.ECS.SourceGenerator | Error | Lifecycle resource field must implement Dispose, Copy and Snapshot hooks
EJ2034 | EntJoy.ECS.SourceGenerator | Error | Lifecycle field must be writable and non-pointer
EJ2035 | EntJoy.ECS.SourceGenerator | Error | Lifecycle hooks are already implemented directly
EJ2036 | EntJoy.ECS.SourceGenerator | Error | Component with resource field must implement lifecycle hooks
EJ2004 | EntJoy.ECS.SourceGenerator | Error | ECS component cannot be nested
EJ2013 | EntJoy.ECS.SourceGenerator | Error | Reactive handler must be accessible
EJ2014 | EntJoy.ECS.SourceGenerator | Error | Reactive ObserverEvents value is invalid
EJ2024 | EntJoy.ECS.SourceGenerator | Error | IJobEntity Execute overload is ambiguous
EJ2025 | EntJoy.ECS.SourceGenerator | Error | IJobEntity query filter attribute is invalid
EJ2026 | EntJoy.ECS.SourceGenerator | Error | Managed list relationship cannot be an Execute column parameter
EJ3001 | EntJoy.ECS.SourceGenerator | Error | Multi-relation slot type must be a partial struct
EJ3002 | EntJoy.ECS.SourceGenerator | Error | Multi-relation slot type must have a RelationSlot Target first field
EJ3003 | EntJoy.ECS.SourceGenerator | Error | Multi-relation slot type cannot be generic or nested
