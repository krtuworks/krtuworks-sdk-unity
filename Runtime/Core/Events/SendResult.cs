#nullable enable

namespace Krtuworks
{
    public sealed class SendResult
    {
        public ProgressFlushResult Progress = new ProgressFlushResult();
        public CrashFlushResult Crashes = new CrashFlushResult();
        public BugFlushResult Bugs = new BugFlushResult();
        public FlushResult Events = new FlushResult();
        public AnnouncementsFlushResult Announcements = new AnnouncementsFlushResult();
    }
}
