mergeInto(LibraryManager.library, {
  KrtuWebLocksAvailable: function () {
    return typeof navigator !== 'undefined' && navigator.locks && typeof navigator.locks.request === 'function' ? 1 : 0;
  },

  // Asks for the lock `name`; answers (ticket, 1) when it is held, (ticket, 0) when it was not free in time or the request failed.
  KrtuWebLockRequest: function (namePtr, timeoutMs, ticket, answered) {
    var name = UTF8ToString(namePtr);
    var table = (Module.krtuWebLocks = Module.krtuWebLocks || {});
    var stop = new AbortController();
    var timer = setTimeout(function () { stop.abort(); }, timeoutMs);
    navigator.locks
      .request(name, { signal: stop.signal }, function () {
        clearTimeout(timer);
        return new Promise(function (release) {
          table[ticket] = release;
          {{{ makeDynCall('vii', 'answered') }}}(ticket, 1);
        });
      })
      .catch(function () {
        clearTimeout(timer);
        {{{ makeDynCall('vii', 'answered') }}}(ticket, 0);
      });
  },

  KrtuWebLockRelease: function (ticket) {
    var table = Module.krtuWebLocks || {};
    var release = table[ticket];
    if (!release) return;
    delete table[ticket];
    release();
  },
});
