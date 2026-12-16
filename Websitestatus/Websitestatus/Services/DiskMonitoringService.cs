namespace Websitestatus.Services;

public sealed class DiskMonitoringService(ILogger<DiskMonitoringService> logger)
{
    public IReadOnlyList<DiskReading> GetUsage()
    {
        var readings = new List<DiskReading>();
        DriveInfo[] drives;
        try
        {
            drives = DriveInfo.GetDrives();
        }
        catch (IOException ex)
        {
            logger.LogError(ex, "Unable to enumerate drives.");
            return [new DiskReading("Unavailable", null)];
        }

        foreach (var drive in drives)
        {
            try
            {
                if (drive.DriveType != DriveType.Fixed)
                {
                    continue;
                }

                if (!drive.IsReady)
                {
                    logger.LogWarning("Fixed drive {Drive} is not ready.", drive.Name);
                    readings.Add(new DiskReading(drive.Name, null));
                    continue;
                }

                long total = drive.TotalSize;
                long free = drive.TotalFreeSpace;
                if (total <= 0 || free < 0 || free > total)
                {
                    logger.LogWarning("Fixed drive {Drive} returned invalid capacity values.", drive.Name);
                    readings.Add(new DiskReading(drive.Name, null));
                    continue;
                }

                readings.Add(new DiskReading(drive.Name, (total - free) * 100d / total));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogError(ex, "Unable to read drive {Drive}.", drive.Name);
                readings.Add(new DiskReading(drive.Name, null));
            }
        }

        if (readings.Count == 0)
        {
            logger.LogWarning("No fixed drives were available for the health check.");
            readings.Add(new DiskReading("Unavailable", null));
        }

        return readings;
    }
}

public readonly record struct DiskReading(string Name, double? UsagePercentage);
