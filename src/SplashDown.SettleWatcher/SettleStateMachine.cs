using SplashDown.Core.Models;

namespace SplashDown.SettleWatcher;

public class SettleStateMachine
{
    public ScreenObservation Classify(IReadOnlyList<FrameSample> samples, SettleWatcherSettings settings)
    {
        ArgumentNullException.ThrowIfNull(samples);
        ArgumentNullException.ThrowIfNull(settings);

        if (samples.Count == 0)
        {
            return new ScreenObservation
            {
                Status = ScreenStatus.Loading,
                ElapsedMs = 0,
                Note = "No samples captured yet."
            };
        }

        var first = samples[0];
        var latest = samples[^1];
        long elapsedLong = Math.Max(0, latest.TimestampMs - first.TimestampMs);
        int elapsedMs = (int)Math.Min(int.MaxValue, elapsedLong);

        bool changeOccurred = false;
        for (int i = 0; i < samples.Count; i++)
        {
            if (samples[i].MotionScore > settings.MotionThreshold)
            {
                changeOccurred = true;
                break;
            }
        }

        // 1. Timeout: sample timestamps span beyond BudgetMs
        if (elapsedLong > settings.BudgetMs)
        {
            return new ScreenObservation
            {
                Status = ScreenStatus.Timeout,
                ElapsedMs = elapsedMs,
                Note = "Settle budget exceeded."
            };
        }

        // 2. Unstable: large motion sustained for at least QuietMs
        int largeMotionStart = samples.Count;
        for (int i = samples.Count - 1; i >= 0; i--)
        {
            if (samples[i].MotionScore > settings.MotionThreshold &&
                samples[i].MotionAreaFraction > settings.LoadingAreaMaxFraction)
            {
                largeMotionStart = i;
            }
            else
            {
                break;
            }
        }

        if (largeMotionStart < samples.Count)
        {
            long largeMotionDuration = latest.TimestampMs - samples[largeMotionStart].TimestampMs;
            if (largeMotionStart < samples.Count - 1 && largeMotionDuration >= settings.QuietMs)
            {
                return new ScreenObservation
                {
                    Status = ScreenStatus.Unstable,
                    ElapsedMs = elapsedMs,
                    Note = "Large sustained motion detected."
                };
            }
        }

        // 3. Loading (spinner): motion above threshold but confined to a small area
        if (latest.MotionScore > settings.MotionThreshold &&
            latest.MotionAreaFraction <= settings.LoadingAreaMaxFraction)
        {
            return new ScreenObservation
            {
                Status = ScreenStatus.Loading,
                ElapsedMs = elapsedMs,
                Note = "Small localized motion detected (spinner)."
            };
        }

        // 4. Settled: motion occurred previously and has stayed at/below threshold for >= QuietMs
        if (changeOccurred && latest.MotionScore <= settings.MotionThreshold)
        {
            int quietStart = samples.Count - 1;
            for (int i = samples.Count - 1; i >= 0; i--)
            {
                if (samples[i].MotionScore <= settings.MotionThreshold)
                {
                    quietStart = i;
                }
                else
                {
                    break;
                }
            }

            long quietDuration = latest.TimestampMs - samples[quietStart].TimestampMs;
            if (quietDuration >= settings.QuietMs)
            {
                return new ScreenObservation
                {
                    Status = ScreenStatus.Settled,
                    ElapsedMs = elapsedMs,
                    Note = "Screen settled after motion."
                };
            }
        }

        // 5. Loading (busy): no motion occurred yet, but latest sample reports system busy
        if (!changeOccurred && latest.IsSystemBusy)
        {
            return new ScreenObservation
            {
                Status = ScreenStatus.Loading,
                ElapsedMs = elapsedMs,
                Note = "App is still busy processing."
            };
        }

        // 6. NoChange: no motion occurred, not busy, and elapsed >= NoChangeGraceMs
        if (!changeOccurred && !latest.IsSystemBusy && elapsedLong >= settings.NoChangeGraceMs)
        {
            return new ScreenObservation
            {
                Status = ScreenStatus.NoChange,
                ElapsedMs = elapsedMs,
                Note = "No visual change detected within grace period."
            };
        }

        // 7. Safe default
        return new ScreenObservation
        {
            Status = ScreenStatus.Loading,
            ElapsedMs = elapsedMs,
            Note = "Waiting for screen to settle."
        };
    }
}
