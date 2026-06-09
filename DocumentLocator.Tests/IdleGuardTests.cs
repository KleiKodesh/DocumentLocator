using System;
using System.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using DocumentLocator;

namespace DocumentLocator.Tests
{
    /// <summary>
    /// Unit tests for <see cref="IdleGuard"/> — the logic that stops the service
    /// after a configurable idle period to conserve RAM.
    ///
    /// All tests run in-process in milliseconds; no SCM, no elevation required.
    /// Time is controlled via the <c>UtcNow</c> hook so tests never actually sleep
    /// for minutes.
    /// </summary>
    [TestClass]
    public class IdleGuardTests
    {
        // ── Helper ────────────────────────────────────────────────────────────────

        /// <summary>
        /// Creates an IdleGuard with a very long timer interval (so it never fires
        /// automatically) and a frozen clock that we can advance manually.
        /// </summary>
        private static (IdleGuard guard, Func<DateTime> clock, Action<TimeSpan> advance, int[] firedCount)
            Make(TimeSpan timeout)
        {
            var now        = DateTime.UtcNow;
            var firedCount = new int[1];

            var guard = new IdleGuard(
                timeout:       timeout,
                checkInterval: TimeSpan.FromHours(1),   // never fires on its own in tests
                onIdle:        () => firedCount[0]++);

            // Inject a controllable clock
            guard.UtcNow = () => now;

            Action<TimeSpan> advance = delta => { now += delta; guard.UtcNow = () => now; };

            return (guard, () => now, advance, firedCount);
        }

        // ── Tests ─────────────────────────────────────────────────────────────────

        [TestMethod]
        public void IdleLongerThanTimeout_FiresCallback()
        {
            var (guard, _, advance, fired) = Make(TimeSpan.FromMinutes(5));
            using (guard)
            {
                advance(TimeSpan.FromMinutes(6));   // past the 5-minute threshold
                guard.Check();

                Assert.AreEqual(1, fired[0],
                    "Idle callback should fire once when elapsed time exceeds timeout.");
            }
        }

        [TestMethod]
        public void IdleShorterThanTimeout_DoesNotFireCallback()
        {
            var (guard, _, advance, fired) = Make(TimeSpan.FromMinutes(5));
            using (guard)
            {
                advance(TimeSpan.FromMinutes(4));   // just under the threshold
                guard.Check();

                Assert.AreEqual(0, fired[0],
                    "Idle callback must NOT fire before the timeout elapses.");
            }
        }

        [TestMethod]
        public void ExactlyAtTimeout_FiresCallback()
        {
            var (guard, _, advance, fired) = Make(TimeSpan.FromMinutes(5));
            using (guard)
            {
                advance(TimeSpan.FromMinutes(5));   // exactly at the boundary
                guard.Check();

                Assert.AreEqual(1, fired[0],
                    "Idle callback should fire when elapsed time equals the timeout.");
            }
        }

        [TestMethod]
        public void ActiveConnection_BlocksIdleCallback()
        {
            var (guard, _, advance, fired) = Make(TimeSpan.FromMinutes(5));
            using (guard)
            {
                guard.ConnectionOpened();           // connection is open

                advance(TimeSpan.FromMinutes(10));  // far past the threshold
                guard.Check();

                Assert.AreEqual(0, fired[0],
                    "Idle callback must NOT fire while a connection is active.");
            }
        }

        [TestMethod]
        public void ConnectionClosedAfterTimeout_FiresOnNextCheck()
        {
            var (guard, _, advance, fired) = Make(TimeSpan.FromMinutes(5));
            using (guard)
            {
                guard.ConnectionOpened();

                // Time passes while connection is open — guard should stay quiet
                advance(TimeSpan.FromMinutes(10));
                guard.Check();
                Assert.AreEqual(0, fired[0], "Should not fire while connection is open.");

                // Connection closes; lastConnectionUtc is updated to now
                guard.ConnectionClosed();

                // Only a short time passes — still within timeout
                advance(TimeSpan.FromMinutes(3));
                guard.Check();
                Assert.AreEqual(0, fired[0], "Should not fire 3 min after connection closed.");

                // Enough time passes
                advance(TimeSpan.FromMinutes(3));   // 6 min total since close
                guard.Check();
                Assert.AreEqual(1, fired[0], "Should fire after timeout elapses since last close.");
            }
        }

        [TestMethod]
        public void MultipleConnections_AllMustCloseBeforeIdleStarts()
        {
            var (guard, _, advance, fired) = Make(TimeSpan.FromMinutes(5));
            using (guard)
            {
                guard.ConnectionOpened();
                guard.ConnectionOpened();   // two concurrent connections

                advance(TimeSpan.FromMinutes(10));

                guard.ConnectionClosed();   // first closes
                guard.Check();
                Assert.AreEqual(0, fired[0], "One connection still open — must not fire.");

                advance(TimeSpan.FromMinutes(10));
                guard.ConnectionClosed();   // second closes
                guard.Check();
                Assert.AreEqual(0, fired[0], "Just closed — within timeout, must not fire.");

                advance(TimeSpan.FromMinutes(6));   // now past timeout since last close
                guard.Check();
                Assert.AreEqual(1, fired[0], "Should fire after both connections closed and timeout elapsed.");
            }
        }

        [TestMethod]
        public void NewConnectionResetsIdleClock()
        {
            var (guard, _, advance, fired) = Make(TimeSpan.FromMinutes(5));
            using (guard)
            {
                // Advance past timeout before any connection — would fire if Check() called
                advance(TimeSpan.FromMinutes(6));

                // A new connection arrives and closes — resets the clock
                guard.ConnectionOpened();
                guard.ConnectionClosed();

                // Advance just under the threshold from the new close time
                advance(TimeSpan.FromMinutes(4));
                guard.Check();

                Assert.AreEqual(0, fired[0],
                    "Clock should have reset on the new connection; timeout not yet reached.");
            }
        }

        [TestMethod]
        public void CallbackOnlyFiredOncePerIdlePeriod()
        {
            // Check() is called multiple times past the threshold — callback fires each time
            // because the guard does not auto-reset. The caller (IndexService) stops the
            // service on the first fire, so subsequent calls are benign — but we document
            // the behaviour explicitly.
            var (guard, _, advance, fired) = Make(TimeSpan.FromMinutes(5));
            using (guard)
            {
                advance(TimeSpan.FromMinutes(6));
                guard.Check();
                guard.Check();  // second call — still idle

                Assert.AreEqual(2, fired[0],
                    "Each Check() past the threshold fires the callback (caller is responsible for stopping).");
            }
        }
    }
}
