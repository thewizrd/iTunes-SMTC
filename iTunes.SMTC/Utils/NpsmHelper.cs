using iTunes.SMTC.Logging;
using NPSMLib;

namespace iTunes.SMTC.Utils
{
    internal static class NpsmHelper
    {
        private const string TAG = nameof(NpsmHelper);

        private static readonly object _probeLock = new();
        private static Task<NowPlayingSessionManager> _inFlightProbe;
        private static int _loggedUnavailable;

        /// <summary>
        /// Attempts to create a <see cref="NowPlayingSessionManager"/> on a background MTA thread
        /// without blocking the caller or spawning duplicate hung COM activation threads if NPSM is unresponsive.
        /// Returns <c>null</c> if creation fails, times out, or is cancelled.
        /// </summary>
        public static async Task<NowPlayingSessionManager> CreateSessionManagerAsync(
            TimeSpan timeout,
            CancellationToken cancellationToken = default)
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                Task<NowPlayingSessionManager> existingProbe = null;
                Task<NowPlayingSessionManager> ownProbe = null;

                lock (_probeLock)
                {
                    if (_inFlightProbe != null && !_inFlightProbe.IsCompleted)
                    {
                        existingProbe = _inFlightProbe;
                    }
                    else
                    {
                        ownProbe = StartCreationThreadLocked();
                    }
                }

                if (existingProbe != null)
                {
                    try
                    {
                        var probeResult = await existingProbe.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
                        if (probeResult == null)
                        {
                            return null;
                        }
                        // Previous in-flight probe succeeded; loop once to create our own instance.
                        continue;
                    }
                    catch (TimeoutException)
                    {
                        LogUnavailableOnce("Timed out waiting for in-flight NowPlayingSessionManager initialization");
                        return null;
                    }
                    catch (OperationCanceledException)
                    {
                        return null;
                    }
                    catch
                    {
                        return null;
                    }
                }

                try
                {
                    var manager = await ownProbe.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
                    if (manager != null)
                    {
                        Interlocked.Exchange(ref _loggedUnavailable, 0);
                    }
                    return manager;
                }
                catch (TimeoutException)
                {
                    LogUnavailableOnce($"Timed out after {timeout.TotalSeconds:0.#}s creating NowPlayingSessionManager");
                    return null;
                }
                catch (OperationCanceledException)
                {
                    return null;
                }
            }

            return null;
        }

        private static Task<NowPlayingSessionManager> StartCreationThreadLocked()
        {
            var tcs = new TaskCompletionSource<NowPlayingSessionManager>(TaskCreationOptions.RunContinuationsAsynchronously);
            var task = tcs.Task;
            _inFlightProbe = task;

            var thread = new Thread(() =>
            {
                try
                {
                    var manager = new NowPlayingSessionManager();
                    tcs.TrySetResult(manager);
                }
                catch (Exception ex)
                {
                    LogUnavailableOnce("Unable to obtain NowPlayingSessionManager instance", ex);
                    tcs.TrySetResult(null);
                }
                finally
                {
                    lock (_probeLock)
                    {
                        if (ReferenceEquals(_inFlightProbe, task))
                        {
                            _inFlightProbe = null;
                        }
                    }
                }
            })
            {
                IsBackground = true,
                Name = "NPSM-SessionManager-Init"
            };

            try
            {
                thread.SetApartmentState(ApartmentState.MTA);
            }
            catch { }

            thread.Start();
            return task;
        }

        private static void LogUnavailableOnce(string message, Exception ex = null)
        {
            if (Interlocked.CompareExchange(ref _loggedUnavailable, 1, 0) == 0)
            {
                if (ex != null)
                {
                    Logger.Error(TAG, ex, message);
                }
                else
                {
                    Logger.Warn(TAG, message);
                }
            }
        }
    }
}
