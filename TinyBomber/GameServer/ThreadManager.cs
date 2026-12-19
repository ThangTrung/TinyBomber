using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

namespace GameServer
{
    internal sealed class ThreadManager
    {
        private List<(Action Run, bool Gameplay)> actionQueue = new();
        private List<(Action Run, bool Gameplay)> nextQueue = new();
        private readonly object queueLock = new();
        internal const int GameplayLimit = 256;
        internal const int DefaultControlLimit = 16_384;
        private readonly int controlLimit;
        private int gameplayOutstanding;
        internal int GameplayPeak { get; private set; }
        internal long GameplayRejected { get; private set; }
        internal long ControlRejected { get; private set; }

        internal ThreadManager(int controlLimit = DefaultControlLimit)
        {
            if (controlLimit <= 0) throw new ArgumentOutOfRangeException(nameof(controlLimit));
            this.controlLimit = controlLimit;
        }

        internal bool TryEnqueueGameplay(Action action)
        {
            lock (queueLock)
            {
                if (gameplayOutstanding >= GameplayLimit)
                {
                    GameplayRejected++;
                    return false;
                }
                nextQueue.Add((action, true));
                GameplayPeak = Math.Max(GameplayPeak, ++gameplayOutstanding);
                return true;
            }
        }

        internal bool TryEnqueueControl(Action action)
        {
            if (action == null)
            {
                Console.WriteLine("[WARNING] Trying to enqueue null Action!");
                return false;
            }

            lock (queueLock)
            {
                if (nextQueue.Count >= controlLimit)
                {
                    ControlRejected++;
                    return false;
                }
                nextQueue.Add((action, false));
                return true;
            }
        }

        public void EnqueueAction(Action action) => TryEnqueueControl(action);

        // Unbounded enqueue reserved for server-initiated teardown/cleanup so disconnects never leak slots under load.
        internal void EnqueueSystemAction(Action action)
        {
            if (action == null) return;
            lock (queueLock) nextQueue.Add((action, false));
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

            foreach (var (action, gameplay) in actionQueue)
            {
                try
                {
                    action();
                    succeeded++;
                }
                catch (Exception ex)
                {
                    failed++;
                    Console.WriteLine($"[ERROR] ThreadManager Exception: {ex.Message}");
                    Console.WriteLine($"[ERROR] StackTrace: {ex.StackTrace}");
                }
                finally
                {
                    if (gameplay) lock (queueLock) gameplayOutstanding--;
                }
            }

            actionQueue.Clear();
            double actionMs = Stopwatch.GetElapsedTime(actionStart).TotalMilliseconds;
            return new ActionBatchMetrics(actionMs, 0, actionsThisFrame, succeeded, failed);
        }

        internal int GetWaitingActionCount()
        {
            lock (queueLock) return nextQueue.Count;
        }

    }
}
