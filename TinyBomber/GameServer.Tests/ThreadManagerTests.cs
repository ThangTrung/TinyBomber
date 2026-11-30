using System;
using System.Collections.Generic;
using System.Threading;
using System.Diagnostics;
using Xunit;

namespace GameServer.Tests
{
    public class ThreadManagerTests
    {
        private readonly ThreadManager queue = new();

        [Fact]
        public void QueuesHaveIndependentBatches()
        {
            var other = new ThreadManager();
            queue.EnqueueAction(() => { });
            Assert.Equal(0, other.DrainActions().BatchSize);
            Assert.Equal(1, queue.DrainActions().BatchSize);
        }

        [Fact]
        public void ThreadManager_EnqueueAndExecute_ActionsExecuteInOrder()
        {
            var results = new List<int>();

            for (int i = 0; i < 10; i++)
            {
                int index = i;
                queue.EnqueueAction(() => results.Add(index));
            }

            queue.UpdateMain();

            Assert.Equal(10, results.Count);
            for (int i = 0; i < 10; i++)
            {
                Assert.Equal(i, results[i]); 
            }
        }

        [Fact]
        public void ThreadManager_MultipleFrames_AllActionsExecute()
        {
            int executedCount = 0;

            for (int i = 0; i < 5; i++)
            {
                queue.EnqueueAction(() => Interlocked.Increment(ref executedCount));
            }

            queue.UpdateMain();

            Assert.Equal(5, executedCount);

            for (int i = 0; i < 3; i++)
            {
                queue.EnqueueAction(() => Interlocked.Increment(ref executedCount));
            }

            queue.UpdateMain();

            Assert.Equal(8, executedCount);
        }

        [Fact]
        public void ThreadManager_NoRaceCondition_1000ConcurrentEnqueues()
        {
            const int actionCount = 1000;

            var threads = new List<Thread>();
            for (int i = 0; i < actionCount; i++)
            {
                var t = new Thread(() =>
                {
                    queue.EnqueueAction(() => { });
                });
                threads.Add(t);
                t.Start();
            }

            foreach (var t in threads)
            {
                t.Join(); 
            }

            queue.UpdateMain();

            Assert.Equal(actionCount, queue.GetTotalActionsProcessed());
        }

        [Fact]
        public void ThreadManager_ExceptionHandling_ContinuesOnException()
        {
            int executedAfterException = 0;

            queue.EnqueueAction(() => throw new InvalidOperationException("Test error"));
            queue.EnqueueAction(() =>
            {
                Interlocked.Increment(ref executedAfterException);
                queue.EnqueueAction(() => Interlocked.Increment(ref executedAfterException));
            });

            queue.UpdateMain();

            Assert.Equal(1, executedAfterException);
            Assert.Equal(1, queue.LastBatchMetrics.Failed);
            Assert.Equal(1, queue.LastBatchMetrics.Succeeded);
            Assert.Equal(2, queue.LastBatchMetrics.BatchSize);
            Assert.Equal(1, queue.GetWaitingActionCount());
            Assert.Equal(1, queue.GetWaitingActionCount());
            queue.UpdateMain();
            Assert.Equal(2, executedAfterException);
            Assert.Equal(0, queue.GetWaitingActionCount());
        }

        [Fact]
        public void AbsoluteDeadlinesSkipMissedPeriodsWithoutCatchUpBurst()
        {
            long period = TickPacer.Period;
            Assert.Equal(11 * period, TickPacer.Next(10 * period, 10 * period + 1));
            Assert.Equal(14 * period, TickPacer.Next(10 * period, 13 * period + 1));
        }

        [Fact]
        public void ThreadManager_FrameRateLimiting_Approximately30FPS()
        {
            int frameCount = 0;

            var stopwatch = Stopwatch.StartNew();

            for (int i = 0; i < 30; i++)
            {
                queue.EnqueueAction(() => Interlocked.Increment(ref frameCount));
                queue.UpdateMain();
            }

            stopwatch.Stop();

            Assert.InRange(stopwatch.ElapsedMilliseconds, 700, 1500);
            Assert.Equal(30, frameCount);
        }

        [Fact]
        public void ThreadManager_PendingActionCount_ReturnsCorrectCount()
        {
            Assert.Equal(0, queue.GetPendingActionCount());

            queue.EnqueueAction(() => { });
            Assert.Equal(1, queue.GetPendingActionCount());

            queue.EnqueueAction(() => { });
            queue.EnqueueAction(() => { });
            Assert.Equal(3, queue.GetPendingActionCount());

            queue.UpdateMain();
            Assert.Equal(0, queue.GetPendingActionCount());
        }

        [Fact]
        public void ThreadManager_EnqueueNull_DoesNotThrow()
        {
            queue.EnqueueAction(null!);
            queue.UpdateMain();
        }

        [Fact]
        public void ThreadManager_StressTest_LargeNumberOfActions()
        {
            const int actionCount = 10000;
            int executedCount = 0;

            for (int i = 0; i < actionCount; i++)
            {
                queue.EnqueueAction(() => Interlocked.Increment(ref executedCount));
            }

            int frameCounter = 0;
            while (queue.GetPendingActionCount() > 0 && frameCounter < 1000)
            {
                queue.UpdateMain();
                frameCounter++;
            }

            Assert.Equal(actionCount, executedCount);
            Assert.Equal(actionCount, queue.GetTotalActionsProcessed());
        }

        [Fact]
        public void ThreadManager_GetFrameCount_IncrementsCorrectly()
        {
            Assert.Equal(0, queue.GetFrameCount());

            queue.UpdateMain();
            Assert.Equal(1, queue.GetFrameCount());

            queue.UpdateMain();
            Assert.Equal(2, queue.GetFrameCount());

            queue.UpdateMain();
            Assert.Equal(3, queue.GetFrameCount());
        }

        [Fact]
        public void ThreadManager_ResetStats_ResetsCounters()
        {
            for (int i = 0; i < 5; i++)
            {
                queue.EnqueueAction(() => { });
            }
            queue.UpdateMain();

            Assert.Equal(5, queue.GetTotalActionsProcessed());
            Assert.Equal(1, queue.GetFrameCount());

            queue.ResetStats();

            Assert.Equal(0, queue.GetTotalActionsProcessed());
            Assert.Equal(0, queue.GetFrameCount());
        }
    }
}