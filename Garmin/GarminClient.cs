using Garmin.Connect;
using Garmin.Connect.Auth;
using Garmin.Connect.Auth.External;
using Garmin.Connect.Exceptions;
using Garmin.Connect.Models;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Garmin2StravaFinalSync.Garmin
{
    public class GarminClient: IGarminClient
    {
        GarminConnectClient client = null;
        private readonly ILogger<GarminClient> _logger;
        private readonly GarminConfig _config;

        public GarminClient(GarminConfig options, ILogger<GarminClient> logger)
        {
            _config = options;
            _logger = logger;
        }

        public Task AuthorizeAsync()
        {
            BasicAuthParameters authParameters = new(_config.GarminLogin, _config.GarminPassword);
            HttpClient httpClient = new();
            var tokenPath = string.IsNullOrWhiteSpace(_config.GarminTokenPath)
                ? Path.Combine(AppContext.BaseDirectory, "garmin-token.json")
                : _config.GarminTokenPath;
            var tokenCache = new FileTokenCache(tokenPath);
            client = new(new GarminConnectContext(httpClient, authParameters, null, tokenCache));
            return Task.CompletedTask;
        }

        public async Task<List<GarminActivity>> GetActivitiesListAsync()
        {
            _logger.LogInformation("Reading Garmin activities, please wait...");

            GarminActivity[] garminActivities = await client.GetActivities(0, 20, CancellationToken.None);

            if (garminActivities.Count() == 0)
            {
                _logger.LogWarning($"No Garmin activities");
            }
            return garminActivities.ToList();
        }
        public async Task<List<GarminActivity>> GetActivitiesListAsync(DateTime startDate, DateTime endDate)
        {
            _logger.LogInformation("Reading Garmin activities, please wait...");

            GarminActivity[] garminActivities = await client.GetActivitiesByDate(startDate, endDate, null, CancellationToken.None);

            if (garminActivities.Count() == 0)
            {
                _logger.LogWarning($"No Garmin activities");
            }
            return garminActivities.ToList();
        }

        public async Task<bool> DownloadActivityAsync(GarminActivity activity, string localPath)
        {
            bool downloaded = false;
            try
            {

                activity.CreateYearDirectories(localPath);

                if (!activity.Exists_Fit(localPath) || !activity.Exists_Gpx(localPath))
                {
                    if (!activity.Exists_Fit(localPath))
                    {
                        _logger.LogInformation($"Downloading FIT for {activity.Name_Fit()}");
                        var array = await client.DownloadActivity(activity.ActivityId, ActivityDownloadFormat.ORIGINAL);
                        using var z = new ZipArchive(new MemoryStream(array), ZipArchiveMode.Read);
                        z.ExtractToDirectory(localPath, true);

                        if (activity.OriginalExists_Fit(localPath))
                        {
                            File.Move(activity.OriginalFullPath_Fit(localPath), activity.FullPath_Fit(localPath), true);
                        }
                        downloaded = true;
                    }

                    if (_config.DownloadGpx && !activity.Exists_Gpx(localPath))
                    {
                        _logger.LogInformation($"Downloading GPX for {activity.Name_Gpx()}");
                        var gpx = await client.DownloadActivity(activity.ActivityId, ActivityDownloadFormat.GPX);
                        await File.WriteAllBytesAsync(activity.FullPath_Gpx(localPath), gpx);

                        downloaded = true;
                    }
                }
            }
            catch (Exception e)
            {
                _logger.LogError(e.ToString());
               downloaded = false;
            }
            return downloaded;
        }

        private const string HealthFileSuffix = "_health.json";
        private static readonly DateTime DefaultHealthStartDate = new(2017, 1, 1);

        public async Task SyncHealthDataAsync(string localPath)
        {
            var yesterday = DateTime.Today.AddDays(-1);
            var startDate = GetHealthStartDate(localPath);
            if (startDate > yesterday)
            {
                startDate = yesterday;
            }

            _logger.LogInformation("Loading Garmin health data from {StartDate} to {EndDate}",
                startDate.ToString("yyyy.MM.dd"), yesterday.ToString("yyyy.MM.dd"));

            for (var day = startDate; day <= yesterday; day = day.AddDays(1))
            {
                // Stop at the first failed day: the next run resumes from the latest file,
                // so continuing would leave a gap that is never filled.
                if (!await DownloadHealthDataAsync(day, localPath))
                {
                    _logger.LogWarning("Health data sync stopped at {Date}, it will continue on the next run",
                        day.ToString("yyyy.MM.dd"));
                    return;
                }

                // Be gentle with Garmin while loading a long history
                if (day < yesterday)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(500));
                }
            }
        }

        /// <summary>Date of the latest saved health file (it is downloaded again), or the default start date.</summary>
        public static DateTime GetHealthStartDate(string localPath)
        {
            if (!Directory.Exists(localPath))
            {
                return DefaultHealthStartDate;
            }

            DateTime? latest = null;
            foreach (var file in Directory.EnumerateFiles(localPath, "*" + HealthFileSuffix, SearchOption.AllDirectories))
            {
                var name = Path.GetFileName(file);
                if (DateTime.TryParseExact(name[..^HealthFileSuffix.Length], "yyyy-MM-dd",
                        CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
                    && (latest == null || date > latest))
                {
                    latest = date;
                }
            }
            return latest ?? DefaultHealthStartDate;
        }

        /// <returns>false when the day could not be loaded and the sync should not go further.</returns>
        private async Task<bool> DownloadHealthDataAsync(DateTime date, string localPath)
        {
            var day = date.Date;
            var failed = 0;
            var requested = 0;
            var interrupted = false;
            var dayName = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            _logger.LogInformation("Reading Garmin health data for {Date}, please wait...", dayName);

            var token = CancellationToken.None;
            var data = new Dictionary<string, object>();

            // Every metric is requested separately: not all devices record all of them,
            // and a failure of one must not lose the others.
            async Task Add<T>(string name, Func<Task<T>> request)
            {
                if (interrupted)
                {
                    return;
                }

                requested++;
                try
                {
                    var value = await request();
                    if (value != null)
                    {
                        data[name] = value;
                    }
                }
                catch (Exception e)
                {
                    failed++;
                    // Rate limit, lost authorization or network: the other requests would fail too
                    interrupted = e is GarminConnectTooManyRequestsException
                        or GarminConnectAuthenticationException
                        or HttpRequestException
                        or OperationCanceledException;
                    _logger.LogWarning("Could not read Garmin {Metric}: {Error}", name, e.Message);
                }
            }

            await Add("summary", () => client.GetUserSummary(day, token));
            await Add("sleep", () => client.GetWellnessSleepData(day, token));
            await Add("heartRate", () => client.GetWellnessHeartRates(day, token));
            await Add("restingHeartRate", () => client.GetRestingHeartRate(day, day, token));
            await Add("hrv", () => client.GetReportHrvStatus(day, day, token));
            await Add("bloodPressure", () => client.GetBloodPressureDaily(day, token));
            await Add("stress", () => client.GetAllDayStress(day, token));
            await Add("bodyBattery", () => client.GetWelnessBodyBatteryData(day, day, token));
            await Add("spo2", () => client.GetSpo2Data(day, token));
            await Add("respiration", () => client.GetRespirationData(day, token));
            await Add("steps", () => client.GetWellnessStepsData(day, token));
            await Add("intensityMinutes", () => client.GetIntensityMinutesData(day, token));
            await Add("hydration", () => client.GetHydrationData(day, token));
            await Add("weight", () => client.GetWeightRange(day, day, token));

            if (interrupted || failed == requested)
            {
                return false;
            }

            if (data.Count == 0)
            {
                _logger.LogWarning("No Garmin health data for {Date}", dayName);
                return true;
            }

            try
            {
                var directory = Path.Combine(localPath, day.Year.ToString(CultureInfo.InvariantCulture));
                Directory.CreateDirectory(directory);
                var filePath = Path.Combine(directory, dayName + HealthFileSuffix);
                var json = JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true });
                await File.WriteAllTextAsync(filePath, json);
                _logger.LogInformation("Saved Garmin health data to {Path}", filePath);
                return true;
            }
            catch (Exception e)
            {
                _logger.LogError(e, "Could not save Garmin health data for {Date}", dayName);
                return false;
            }
        }
    }

    public static class GarminExtensions
    {
        public static void CreateYearDirectories(this GarminActivity activity, string localPath)
        {
            var year = activity.StartTimeLocal.Year.ToString();
            if (!Directory.Exists(Path.Combine(localPath, year)))
            {
                Directory.CreateDirectory(Path.Combine(localPath, year));
            }
            if (!Directory.Exists(Path.Combine(localPath, "gpx", year)))
            {
                Directory.CreateDirectory(Path.Combine(localPath, "gpx", year));
            }
        }

        public static bool Exists_Gpx(this GarminActivity activity, string localPath)
        {
            return File.Exists(activity.FullPath_Gpx(localPath));
        }

        public static bool Exists_Fit(this GarminActivity activity, string localPath)
        {
            return File.Exists(activity.FullPath_Fit(localPath));
        }

        public static bool OriginalExists_Fit(this GarminActivity activity, string localPath)
        {
            return File.Exists(activity.OriginalFullPath_Fit(localPath));
        }

        public static bool OriginalExists_Gpx(this GarminActivity activity, string localPath)
        {
            return File.Exists(activity.OriginalFullPath_Gpx(localPath));
        }

        public static string OriginalFullPath_Fit(this GarminActivity activity, string localPath)
        {
            return Path.Combine(localPath, activity.OriginalName_Fit());
        }

        public static string OriginalFullPath_Gpx(this GarminActivity activity, string localPath)
        {
            return Path.Combine(localPath, activity.OriginalName_Gpx());
        }

        public static string FullPath_Fit(this GarminActivity activity, string localPath)
        {
            return Path.Combine(localPath, activity.StartTimeLocal.Year.ToString(), activity.Name_Fit());
        }

        public static string FullPath_Gpx(this GarminActivity activity, string localPath)
        {
            return Path.Combine(localPath, "gpx", activity.StartTimeLocal.Year.ToString(), activity.Name_Gpx());
        }

        public static string Name_Fit(this GarminActivity activity)
        {
            return $"{activity.Name()}.fit";
        }

        public static string Name_Gpx(this GarminActivity activity)
        {
            return $"{activity.Name()}.gpx";
        }

        public static string OriginalName_Fit(this GarminActivity activity)
        {
            return $"{activity.OriginalName()}.fit";
        }
        public static string OriginalName_Gpx(this GarminActivity activity)
        {
            return $"{activity.OriginalName()}.gpx";
        }


        private static string OriginalName(this GarminActivity activity)
        {
            return $"{activity.ActivityId}_ACTIVITY";
        }

        private static string Name(this GarminActivity activity)
        {
            return $"{activity.StartTimeLocal:yyyyMMdd_HHmm}_{activity.ActivityType.TypeKey}_{activity.ActivityId}";
        }
    }
}
