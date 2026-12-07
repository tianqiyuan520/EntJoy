// JobSystemStatsFields.h
// 统计字段清单一源：结构体声明与 ABI 指针都从这里派生。
// 该文件可被重复包含（无 include guard），调用方使用后自行 #undef。
#define JOB_STATS_FIELDS(X) \
        X(unsigned long long, completeWaitLoops) \
        X(unsigned long long, assistAttempts) \
        X(unsigned long long, assistExecuted) \
        X(unsigned long long, frameTasksSubmitted) \
        X(unsigned long long, frameTasksCompleted) \
        X(unsigned long long, workerExecutedRanges) \
        X(unsigned long long, mainExecutedRanges) \
        X(unsigned long long, stealCount) \
        X(unsigned long long, parkWakeCount) \
        X(unsigned long long, deferredRuns) \
        X(unsigned long long, publishedJobs) \
        X(unsigned long long, prewakeCount) \
        X(unsigned long long, hotSpinHits) \
        X(unsigned long long, waitFallbacks) \
        X(unsigned long long, notifiedWorkers) \
        X(unsigned long long, workerClaimedTokens) \
        X(unsigned long long, mainClaimedTokens) \
        X(unsigned long long, coldBatches) \
        X(unsigned long long, activeWorkersPeak) \
        X(unsigned long long, wakeLatencyEwmaNs) \
        X(unsigned long long, scheduleModePublishNoAssist) \
        X(unsigned long long, scheduleModePublishAssist) \
        X(unsigned long long, scheduleModeDeferTinyOnly) \
        X(unsigned long long, scheduleModeImmediateNative) \
        X(unsigned long long, scheduleModeDeferredPublish) \
        X(unsigned long long, scheduleModeDeferredPublishNoAssist) \
        X(int, frameQueueDepthPeak) \
        X(unsigned long long, publishToCompletionEwmaNs) /* ABI = 3。C# 与 Unity 侧 port 必须与本结构体同序同步。 */ \
        X(unsigned long long, perRangeExecEwmaNs) \
        X(unsigned long long, assistExecPctEwma) \
        X(unsigned long long, completionOverheadUs) \
        X(unsigned long long, workerTargetTotal) /* Tile/partition fields; keep order in sync with C#. */ \
        X(unsigned long long, totalTilesPublished) \
        X(unsigned long long, localTiles) \
        X(unsigned long long, stolenTiles) \
        X(unsigned long long, assistTiles) \
        X(unsigned long long, stealAttempts) \
        X(unsigned long long, stealSuccesses) \
        X(unsigned long long, permitsReleased) \
        X(unsigned long long, victimScans) \
        X(unsigned long long, stealEmptyExits) \
        X(unsigned long long, batchStorageCreated) \
        X(unsigned long long, batchStorageReused) \
        X(unsigned long long, batchStorageReturned) \
        X(unsigned long long, batchStorageDropped) \
        X(unsigned long long, submitToFirstWorkerEwmaNs) \
        X(unsigned long long, workerStartSpreadEwmaNs) \
        X(unsigned long long, lastTileToTopologyDoneEwmaNs) \
        X(unsigned long long, completeWakeToReturnEwmaNs) \
        X(unsigned long long, nativeBatches) \
        X(unsigned long long, invalidBackendSelections) \
        X(unsigned long long, timingSampleCount) /* Exact per-batch timing distribution; keep order in sync with C#. */ \
        X(unsigned long long, timingSamplesDropped) \
        X(unsigned long long, batchTotalP50Ns) \
        X(unsigned long long, batchTotalP95Ns) \
        X(unsigned long long, batchTotalP99Ns) \
        X(unsigned long long, batchTotalMaxNs) \
        X(unsigned long long, submitToFirstWorkerP50Ns) \
        X(unsigned long long, submitToFirstWorkerP95Ns) \
        X(unsigned long long, submitToFirstWorkerP99Ns) \
        X(unsigned long long, submitToFirstWorkerMaxNs) \
        X(unsigned long long, workerStartSpreadP50Ns) \
        X(unsigned long long, workerStartSpreadP95Ns) \
        X(unsigned long long, workerStartSpreadP99Ns) \
        X(unsigned long long, workerStartSpreadMaxNs) \
        X(unsigned long long, executionSpanP50Ns) \
        X(unsigned long long, executionSpanP95Ns) \
        X(unsigned long long, executionSpanP99Ns) \
        X(unsigned long long, executionSpanMaxNs) \
        X(unsigned long long, maxRangeP50Ns) \
        X(unsigned long long, maxRangeP95Ns) \
        X(unsigned long long, maxRangeP99Ns) \
        X(unsigned long long, maxRangeMaxNs) \
        X(unsigned long long, slowBatchId) \
        X(unsigned long long, slowBatchTotalNs) \
        X(unsigned long long, slowSubmitToFirstWorkerNs) \
        X(unsigned long long, slowWorkerStartSpreadNs) \
        X(unsigned long long, slowExecutionSpanNs) \
        X(unsigned long long, slowMaxRangeNs) \
        X(unsigned long long, slowCoreMigrations) \
        X(unsigned long long, slowAssistTiles) \
        X(unsigned long long, slowRangeThreadCpuNs) \
        X(unsigned long long, slowRangeThreadCycles) \
        X(unsigned long long, slowBatchMinRangeThreadCycles) \
        X(unsigned long long, slowBatchAverageRangeThreadCycles) \
        X(int, slowRangeIndex) \
        X(int, slowRangeWorker) \
        X(int, slowRangeStartLogicalCore) \
        X(int, slowRangeEndLogicalCore) \
        X(int, slowRangeStartPhysicalCore) \
        X(int, slowRangeEndPhysicalCore)
