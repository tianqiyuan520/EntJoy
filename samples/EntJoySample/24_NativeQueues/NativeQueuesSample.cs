//using System;
//using EntJoy.Collections;
//using NativeTranspiler;
//using NativeTranspiler.Bindings;

//namespace EntJoySample.NativeQueuesSample
//{
//    internal static class NativeQueuesSample
//    {
//        // 原生静态函数只查询状态和队首，不消费元素。
//        [NativeTranspile]
//        public static void ReadNativeQueues(NativeQueue<int> queue, NativeRingQueue<int> ring, NativeArray<int> output)
//        {
//            output[0] = queue.Count;
//            output[1] = queue.Capacity;
//            int queueHead = -1;
//            output[2] = queue.TryPeek(out queueHead) ? 1 : 0;
//            output[3] = queueHead;
//            output[4] = queue.IsEmpty ? 1 : 0;
//            output[5] = ring.Count;
//            output[6] = ring.Capacity;
//            int ringHead = -1;
//            output[7] = ring.TryPeek(out ringHead) ? 1 : 0;
//            output[8] = ringHead;
//            output[9] = ring.IsEmpty ? 1 : 0;
//            output[10] = ring.IsFull ? 1 : 0;
//        }

//        public static void Main()
//        {
//            using var growable = new NativeQueue<int>(2, Allocator.Persistent);
//            growable.Enqueue(10);
//            growable.Enqueue(20);
//            growable.Enqueue(30);
//            using var ring = new NativeRingQueue<int>(3, Allocator.Persistent);
//            ring.Enqueue(7);
//            ring.Enqueue(8);
//            ring.Enqueue(9);

//            // 静态函数直接读取两个队列的同一份状态。
//            using var output = new NativeArray<int>(11, Allocator.Persistent);
//            NativeExports.ReadNativeQueues(growable, ring, output);
//            Console.WriteLine($"Native: queue={output[0]}/{output[1]} head={output[3]} empty={output[4] == 1} ring={output[5]}/{output[6]} head={output[8]} empty={output[9] == 1} full={output[10] == 1}");

//            // 原生查询不消费元素，托管侧继续按 FIFO 出队并验证环形队列的满拒绝。
//            Console.WriteLine($"Growable: first={growable.Dequeue()} count={growable.Count} capacity={growable.Capacity} remaining={growable.Dequeue()},{growable.Dequeue()}");

//            bool rejected = !ring.TryEnqueue(10);
//            int first = ring.Dequeue();
//            ring.Enqueue(10);
//            bool stillFull = !ring.TryEnqueue(11);
//            Console.WriteLine($"Ring: rejected={rejected} first={first} stillFull={stillFull} count={ring.Count} order={ring.Dequeue()},{ring.Dequeue()},{ring.Dequeue()}");
//        }
//    }
//}
