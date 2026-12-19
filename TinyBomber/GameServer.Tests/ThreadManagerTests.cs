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

            queue.DrainActions();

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

            queue.DrainActions();

            Assert.Equal(5, executedCount);

            for (int i = 0; i < 3; i++)
            {
                queue.EnqueueAction(() => Interlocked.Increment(ref executedCount));
            }

            queue.DrainActions();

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

            Assert.Equal(actionCount, queue.DrainActions().Succeeded);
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

            var batch = queue.DrainActions();

            Assert.Equal(1, executedAfterException);
            Assert.Equal(1, batch.Failed);
            Assert.Equal(1, batch.Succeeded);
            Assert.Equal(2, batch.BatchSize);
            Assert.Equal(1, queue.GetWaitingActionCount());
            queue.DrainActions();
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

            long deadline = Stopwatch.GetTimestamp() + TickPacer.Period;
            var stopwatch = Stopwatch.StartNew();

            for (int i = 0; i < 30; i++)
            {
                queue.EnqueueAction(() => Interlocked.Increment(ref frameCount));
                var batch = queue.DrainActions();
                TickPacer.WaitUntil(deadline, batch);
                deadline = TickPacer.Next(deadline, Stopwatch.GetTimestamp());
            }

            stopwatch.Stop();

            Assert.InRange(stopwatch.ElapsedMilliseconds, 700, 1500);
            Assert.Equal(30, frameCount);
        }

        [Fact]
        public void ThreadManager_PendingActionCount_ReturnsCorrectCount()
        {
            Assert.Equal(0, queue.GetWaitingActionCount());

            queue.EnqueueAction(() => { });
            Assert.Equal(1, queue.GetWaitingActionCount());

            queue.EnqueueAction(() => { });
            queue.EnqueueAction(() => { });
            Assert.Equal(3, queue.GetWaitingActionCount());

            queue.DrainActions();
            Assert.Equal(0, queue.GetWaitingActionCount());
        }

        [Fact]
        public void ThreadManager_EnqueueNull_DoesNotThrow()
        {
            queue.EnqueueAction(null!);
            queue.DrainActions();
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

            Assert.Equal(actionCount, queue.DrainActions().Succeeded);
            Assert.Equal(actionCount, executedCount);
            Assert.Equal(0, queue.GetWaitingActionCount());
        }

        [Fact]
        public void TryEnqueueGameplay_RespectsCustomLimitAndReleasesBatchQuotaAfterDrain()
        {
            var bounded = new ThreadManager(gameplayLimit: 4);
            int executed = 0;
            bool inFlightAccepted = true;

            Assert.True(bounded.TryEnqueueGameplay(() =>
            {
                executed++;
                inFlightAccepted = bounded.TryEnqueueGameplay(() => executed = -1);
            }));
            for (int i = 1; i < 4; i++)
                Assert.True(bounded.TryEnqueueGameplay(() => executed++));

            Assert.False(bounded.TryEnqueueGameplay(() => executed = -1));
            Assert.Equal(4, bounded.GameplayPeak);
            Assert.Equal(1, bounded.GameplayRejected);

            var batch = bounded.DrainActions();
            Assert.Equal(4, batch.Succeeded);
            Assert.Equal(4, executed);
            Assert.False(inFlightAccepted);
            Assert.Equal(2, bounded.GameplayRejected);

            for (int i = 0; i < 4; i++)
                Assert.True(bounded.TryEnqueueGameplay(() => executed++));
            Assert.Equal(4, bounded.DrainActions().Succeeded);
            Assert.Equal(8, executed);
        }
    }
}
