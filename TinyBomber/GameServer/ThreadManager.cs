using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

namespace GameServer
{
    internal sealed class ThreadManager
    {
        private List<Action> actionQueue = new();
        private List<Action> nextQueue = new();
        private readonly object queueLock = new();
        private int totalActionsProcessed;
        private long frameCount;
        internal ActionBatchMetrics LastBatchMetrics { get; private set; }

        public void EnqueueAction(Action action)
        {
            if (action == null)
            {
                Console.WriteLine("[WARNING] Trying to enqueue null Action!");
                return;
            }

            lock (queueLock)
            {
                nextQueue.Add(action);
            }
        }

        public void UpdateMain()
        {
            long started = Stopwatch.GetTimestamp();
            var batch = DrainActions();
            LastBatchMetrics = TickPacer.WaitUntil(started + TickPacer.Period, batch);
        }

        internal ActionBatchMetrics DrainActions()
        {
            long actionStart = Stopwatch.GetTimestamp();

            lock (queueLock)
            {
                var temp = actionQueue;
                actionQueue = nextQueue;
                nextQueue = temp;
            }

            int actionsThisFrame = actionQueue.Count;
            int succeeded = 0;
            int failed = 0;

            foreach (var action in actionQueue)
            {
                try
                {
                    action?.Invoke();
                    totalActionsProcessed++;
                    succeeded++;
                }
                catch (Exception ex)
                {
                    failed++;
                    Console.WriteLine($"[ERROR] ThreadManager Exception: {ex.Message}");
                    Console.WriteLine($"[ERROR] StackTrace: {ex.StackTrace}");
                }
            }

            actionQueue.Clear();
            double actionMs = Stopwatch.GetElapsedTime(actionStart).TotalMilliseconds;
            frameCount++;
            return LastBatchMetrics = new ActionBatchMetrics(actionMs, 0, actionsThisFrame, succeeded, failed);
        }

        public int GetPendingActionCount()
        {
            lock (queueLock)
            {
                return nextQueue.Count + actionQueue.Count;
            }
        }

        internal int GetWaitingActionCount()
        {
            lock (queueLock) return nextQueue.Count;
        }

        public int GetTotalActionsProcessed()
        {
            return totalActionsProcessed;
        }

        public long GetFrameCount()
        {
            return frameCount;
        }

        public void ResetStats()
        {
            lock (queueLock)
            {
                actionQueue.Clear();
                nextQueue.Clear();
            }

            totalActionsProcessed = 0;
            frameCount = 0;
        }

    }
}