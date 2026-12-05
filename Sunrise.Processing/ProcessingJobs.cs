using Hangfire;
using Sunrise.Processing.Beatmaps.Jobs;
using Sunrise.Processing.Calculations.Jobs;

namespace Sunrise.Processing;

public static class ProcessingJobs
{
    public static void Initialize(IRecurringJobManager recurringJobManager)
    {
        recurringJobManager.RemoveIfExists("Process score queue");
        recurringJobManager.AddOrUpdate<CalculationRunJob>("Advance calculation run", service => service.Run(CancellationToken.None), Cron.Minutely);
        recurringJobManager.AddOrUpdate<BeatmapCheckJob>("Check beatmap hashes", service => service.Run(CancellationToken.None), Cron.Minutely);
    }
}
