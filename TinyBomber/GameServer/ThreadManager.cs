using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace GameServer
{
    internal sealed class ThreadManager
    {
        private List<Action> actionQueue = new();
        private List<Action> nextQueue = new();
        private readonly object queueLock = new();
        internal const int GameplayLimit = 2048;
        private readonly int gameplayLimit;
        private int nextGameplayCount;
        private int gameplayOutstanding;
        internal int GameplayPeak { get; private set; }
        internal long GameplayRejected { get; private set; }

        internal ThreadManager(int gameplayLimit = GameplayLimit)
        {
            if (gameplayLimit <= 0) throw new ArgumentOutOfRangeException(nameof(gameplayLimit));
            this.gameplayLimit = gameplayLimit;
        }

        internal bool TryEnqueueGameplay(Action action)
        {
            lock (queueLock)
            {
                if (gameplayOutstanding >= gameplayLimit)
                {
                    GameplayRejected++;
                    return false;
                }
                nextQueue.Add(action);
                nextGameplayCount++;
                GameplayPeak = Math.Max(GameplayPeak, ++gameplayOutstanding);
                return true;
            }
        }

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

        internal ActionBatchMetrics DrainActions()
        {
            long actionStart = Stopwatch.GetTimestamp();
            int gameplayCount;

            lock (queueLock)
            {
                var temp = actionQueue;
                actionQueue = nextQueue;
                nextQueue = temp;
                gameplayCount = nextGameplayCount;
                nextGameplayCount = 0;
            }

            int actionsThisFrame = actionQueue.Count;
            int succeeded = 0;
            int failed = 0;

            try
            {
                for (int i = 0; i < actionsThisFrame; i++)
                {
                    try
                    {
                        actionQueue[i]();
                        succeeded++;
                    }
                    catch (Exception ex)
                    {
                        failed++;
                        Console.WriteLine($"[ERROR] ThreadManager Exception: {ex.Message}");
                        Console.WriteLine($"[ERROR] StackTrace: {ex.StackTrace}");
                    }
                }
            }
            finally
            {
                actionQueue.Clear();
                if (gameplayCount > 0)
                {
                    // Decrement once per batch after execution to eliminate per-action locking while preserving in-flight backpressure.
                    lock (queueLock) gameplayOutstanding -= gameplayCount;
                }
            }

            double actionMs = Stopwatch.GetElapsedTime(actionStart).TotalMilliseconds;
            return new ActionBatchMetrics(actionMs, 0, actionsThisFrame, succeeded, failed);
        }

        internal int GetWaitingActionCount()
        {
            lock (queueLock) return nextQueue.Count;
        }
    }
}
