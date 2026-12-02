#nullable enable
using System;
using System.Linq;
using System.Threading.Tasks;
using Krtuworks.Internal;
using UnityEngine;

namespace Krtuworks.Unity
{
    /// <summary>
    /// The errors the game does not catch, as crash reports: the log's exceptions (Unity logs the ones its own loop catches),
    /// the AppDomain's unhandled exceptions and the tasks' unobserved ones. The client keeps the report on the device and
    /// sends it; a recursion guard keeps the SDK's own failures from reporting themselves.
    /// </summary>
    internal static class KrtuworksCrashHooks
    {
        static volatile KrtuworksClient? client;
        static bool installed;

        /// <summary>True while a handler of this thread is running: whatever it logs is not reported again.</summary>
        [ThreadStatic] static bool reporting;

        /// <summary>A terminating exception waits this long for its report to reach the device before the process goes.</summary>
        const int DyingWaitMs = 2000;

        internal static void Install(KrtuworksClient target)
        {
            Uninstall();
            client = target;
            Application.logMessageReceivedThreaded += OnLog;
            AppDomain.CurrentDomain.UnhandledException += OnUnhandled;
            TaskScheduler.UnobservedTaskException += OnUnobserved;
            installed = true;
        }

        internal static void Uninstall()
        {
            if (installed)
            {
                Application.logMessageReceivedThreaded -= OnLog;
                AppDomain.CurrentDomain.UnhandledException -= OnUnhandled;
                TaskScheduler.UnobservedTaskException -= OnUnobserved;
            }
            installed = false;
            client = null;
        }

        /// <summary>An exception nothing in the game's own code catches, not one that only the SDK's own work threw (a send that failed in the background).</summary>
        static bool IsTheSdksOwn(CrashThrown thrown) =>
            thrown.Frames.Count > 0 && thrown.Frames.All(f => f.InApp != true) && thrown.Frames[0].Function?.StartsWith("Krtuworks.", StringComparison.Ordinal) == true;

        static void OnLog(string condition, string stackTrace, LogType type)
        {
            if (type != LogType.Exception) return;
            Report(CrashStacks.FromLog(condition, stackTrace), false);
        }

        static void OnUnhandled(object sender, UnhandledExceptionEventArgs e)
        {
            if (!(e.ExceptionObject is Exception error)) return;
            Report(CrashStacks.Describe(error), e.IsTerminating);
        }

        static void OnUnobserved(object sender, UnobservedTaskExceptionEventArgs e)
        {
            var error = e.Exception.Flatten().InnerExceptions.FirstOrDefault() ?? e.Exception;
            Report(CrashStacks.Describe(error), false);
        }

        static void Report(CrashThrown thrown, bool terminating)
        {
            var target = client;
            if (target == null || reporting || IsTheSdksOwn(thrown)) return;
            reporting = true;
            try
            {
                // A process that is ending cannot take a picture (the main loop that would is gone) and must have the report on the device before it goes;
                // the wait runs on a pool thread so it does not depend on the thread that is dying.
                if (terminating) Task.Run(() => target.CaptureUnhandledAsync(thrown, true, false)).Wait(DyingWaitMs);
                else _ = Send(target, thrown);
            }
            catch (Exception)
            {
                // Reporting a crash must never be a crash of its own.
            }
            finally
            {
                reporting = false;
            }
        }

        static async Task Send(KrtuworksClient target, CrashThrown thrown)
        {
            try { await target.CaptureUnhandledAsync(thrown, false, true); }
            catch (Exception) { /* the report could not be kept; the game goes on */ }
        }
    }
}
