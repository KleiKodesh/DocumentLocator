using System;
using System.Threading;

namespace DocumentLocator
{
    /// <summary>
    /// Tracks connection activity and fires a callback when the service has been
    /// idle (zero active connections, no new connection) for longer than
    /// <see cref="Timeout"/>.
    ///
    /// Extracted from <see cref="IndexService"/> so the logic can be unit-tested
    /// without involving the SCM or ServiceBase.
    /// </summary>
    public sealed class IdleGuard : IDisposable
    {
        /// <summary>How long with no connections before <see cref="_onIdle"/> fires.</summary>
        public readonly TimeSpan Timeout;

        private readonly Action  _onIdle;
        private readonly Timer   _timer;

        private volatile int _activeConnections = 0;
        private DateTime     _lastConnectionUtc;

        // Settable in tests to freeze time without Thread.Sleep
        public Func<DateTime> UtcNow = () => DateTime.UtcNow;

        /// <param name="timeout">Idle duration before the callback fires.</param>
        /// <param name="checkInterval">How often to poll. Defaults to 1 minute.</param>
        /// <param name="onIdle">Called once when the idle threshold is crossed.</param>
        public IdleGuard(TimeSpan timeout, TimeSpan? checkInterval, Action onIdle)
        {
            Timeout            = timeout;
            _onIdle            = onIdle ?? throw new ArgumentNullException(nameof(onIdle));
            _lastConnectionUtc = UtcNow();

            var interval = checkInterval ?? TimeSpan.FromMinutes(1);
            _timer = new Timer(_ => Check(), null, interval, interval);
        }

        /// <summary>Call when a client connection opens.</summary>
        public void ConnectionOpened()
        {
            Interlocked.Increment(ref _activeConnections);
            _lastConnectionUtc = UtcNow();
        }

        /// <summary>Call when a client connection closes.</summary>
        public void ConnectionClosed()
        {
            _lastConnectionUtc = UtcNow();
            Interlocked.Decrement(ref _activeConnections);
        }

        /// <summary>
        /// Evaluates the idle condition. Called automatically by the timer;
        /// also callable directly from tests.
        /// </summary>
        public void Check()
        {
            if (_activeConnections > 0) return;
            if ((UtcNow() - _lastConnectionUtc) >= Timeout)
                _onIdle();
        }

        public void Dispose() => _timer.Dispose();
    }
}
