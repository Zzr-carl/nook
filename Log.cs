using System;
using System.Collections.Concurrent;
using System.IO;
using System.Text;
using System.Threading;

namespace Nook
{
    /// <summary>异步无阻塞日志，带 2MB 自动轮转，避免在 UI 线程同步写盘导致卡顿。</summary>
    internal static class Log
    {
        private const long MaxBytes = 2L * 1024 * 1024;

        public static readonly string FilePath =
            Path.Combine(Path.GetTempPath(), "nook.log");

        private static readonly string OldPath =
            Path.Combine(Path.GetTempPath(), "nook.old.log");

        private static readonly ConcurrentQueue<string> Queue = new();
        private static readonly AutoResetEvent Signal = new(false);
        private static int _writesSinceRotateCheck;

        static Log()
        {
            RotateIfNeeded();
            var worker = new Thread(DrainLoop)
            {
                IsBackground = true,
                Priority = ThreadPriority.BelowNormal,
                Name = "Nook.Log"
            };
            worker.Start();
        }

        public static void Write(string message)
        {
            Queue.Enqueue($"{DateTime.Now:HH:mm:ss.fff}  {message}\r\n");
            Signal.Set();
        }

        public static void Flush()
        {
            DrainOnce();
        }

        private static void DrainLoop()
        {
            while (true)
            {
                Signal.WaitOne(1000);
                DrainOnce();
            }
        }

        private static void DrainOnce()
        {
            if (Queue.IsEmpty) return;

            var sb = new StringBuilder();
            while (Queue.TryDequeue(out string? line))
            {
                sb.Append(line);
                _writesSinceRotateCheck++;
            }

            if (sb.Length == 0) return;

            try
            {
                if (_writesSinceRotateCheck >= 200)
                {
                    _writesSinceRotateCheck = 0;
                    RotateIfNeeded();
                }

                File.AppendAllText(FilePath, sb.ToString());
            }
            catch { }
        }

        private static void RotateIfNeeded()
        {
            try
            {
                var info = new FileInfo(FilePath);
                if (info.Exists && info.Length > MaxBytes)
                    File.Move(FilePath, OldPath, true);
            }
            catch { }
        }
    }
}
