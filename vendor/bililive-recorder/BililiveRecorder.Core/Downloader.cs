using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using BililiveRecorder.Core.Event;
using BililiveRecorder.Core.Recording;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using Polly;
using Serilog;
using Serilog.Events;

namespace BililiveRecorder.Core
{
    internal class Downloader : IDownloader, IDisposable
    {
        private readonly object recordStartLock = new object();
        private readonly SemaphoreSlim recordRetryDelaySemaphoreSlim = new SemaphoreSlim(1, 1);
        private readonly IServiceScope scope;
        private readonly IServiceProvider serviceProvider;
        private readonly ILogger loggerWithoutContext;
        private ILogger logger;

        private bool disposedValue;
        private int shortId;
        private string name = string.Empty;
        private long uid;
        private string title = string.Empty;
        private string areaNameParent = string.Empty;
        private string areaNameChild = string.Empty;
        private bool streaming;
        private bool autoRecordForThisSession = true;
        private IRecordTask? recordTask;

        public int ShortId
        {
            get => this.shortId;
            private set => this.SetField(ref this.shortId, value);
        }

        public string Name
        {
            get => this.name;
            private set => this.SetField(ref this.name, value);
        }

        public long Uid
        {
            get => this.uid;
            private set => this.SetField(ref this.uid, value);
        }

        public string Title
        {
            get => this.title;
            private set => this.SetField(ref this.title, value);
        }

        public string AreaNameParent
        {
            get => this.areaNameParent;
            private set => this.SetField(ref this.areaNameParent, value);
        }

        public string AreaNameChild
        {
            get => this.areaNameChild;
            private set => this.SetField(ref this.areaNameChild, value);
        }

        public JObject? RawBilibiliApiJsonData { get; private set; }

        public bool AutoRecordForThisSession
        {
            get => this.autoRecordForThisSession;
            private set => this.SetField(ref this.autoRecordForThisSession, value);
        }

        public bool Recording => this.recordTask is not null;

        public DownloaderConfig DownloaderConfig { get; }

        public RoomStats Stats { get; } = new RoomStats();

        public Guid ObjectId { get; } = Guid.NewGuid();

        public event EventHandler<RecordSessionStartedEventArgs>? RecordSessionStarted;
        public event EventHandler<RecordSessionEndedEventArgs>? RecordSessionEnded;
        public event EventHandler<RecordFileOpeningEventArgs>? RecordFileOpening;
        public event EventHandler<RecordFileClosedEventArgs>? RecordFileClosed;
        public event EventHandler<IOStatsEventArgs>? IOStats;
        public event EventHandler<RecordingStatsEventArgs>? RecordingStats;
        public event PropertyChangedEventHandler? PropertyChanged;

        public Downloader(IServiceScope scope, DownloaderConfig downloaderConfig, ILogger logger)
        {
            this.scope = scope ?? throw new ArgumentNullException(nameof(scope));
            this.serviceProvider = scope.ServiceProvider;
            this.DownloaderConfig = downloaderConfig ?? throw new ArgumentNullException(nameof(downloaderConfig));
            this.loggerWithoutContext = (logger ?? throw new ArgumentNullException(nameof(logger))).ForContext<Room>();
            this.logger = this.loggerWithoutContext.ForContext("RoomId", 0, destructureObjects: false);
        }

        public void SplitOutput()
        {
            if (this.disposedValue)
                return;

            lock (this.recordStartLock)
            {
                this.recordTask?.SplitOutput();
            }
        }

        public async Task StartRecord(IServiceProvider sp)
        {
            if (this.disposedValue)
                return;

            this.AutoRecordForThisSession = true;
            try
            {
                await this.CreateAndStartNewRecordTask(this.DownloaderConfig.Url, this.DownloaderConfig.OutputPath).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                this.logger.Write(ex is ExecutionRejectedException ? LogEventLevel.Verbose : LogEventLevel.Error, ex, "尝试开始录制时出错");
            }
        }

        public void StopRecord()
        {
            if (this.disposedValue)
                return;

            lock (this.recordStartLock)
            {
                this.AutoRecordForThisSession = false;
                if (this.recordTask is not null)
                {
                    this.recordTask.RequestStop();
                }
            }
        }

        private async Task CreateAndStartNewRecordTask(string url, string dstPath)
        {
            if (this.disposedValue || this.recordTask is not null)
                return;

            var factory = ActivatorUtilities.CreateFactory(typeof(DownloaderRecordTask), new[] { typeof(IDownloader) });
            var task = (IRecordTask)factory.Invoke(this.serviceProvider, new object[] { this });
            this.recordTask = task;
            task.IOStats += this.RecordTask_IOStats;
            task.RecordingStats += this.RecordTask_RecordingStats;
            task.RecordFileOpening += this.RecordTask_RecordFileOpening;
            task.RecordFileClosed += this.RecordTask_RecordFileClosed;
            task.RecordSessionEnded += this.RecordTask_RecordSessionEnded;

            try
            {
                await task.StartAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                this.logger.Write(ex is ExecutionRejectedException ? LogEventLevel.Verbose : LogEventLevel.Error, ex, "开始录制时出错");
                this.recordTask = null;
            }
        }

        private void RecordTask_IOStats(object? sender, IOStatsEventArgs e)
        {
            this.Stats.StreamHost = e.StreamHost;
            this.Stats.StartTime = e.StartTime;
            this.Stats.EndTime = e.EndTime;
            this.Stats.Duration = e.Duration;
            this.Stats.NetworkBytesDownloaded = e.NetworkBytesDownloaded;
            this.Stats.NetworkMbps = e.NetworkMbps;
            this.Stats.DiskWriteDuration = e.DiskWriteDuration;
            this.Stats.DiskBytesWritten = e.DiskBytesWritten;
            this.Stats.DiskMBps = e.DiskMBps;
            this.IOStats?.Invoke(this, e);
        }

        private void RecordTask_RecordingStats(object? sender, RecordingStatsEventArgs e)
        {
            this.Stats.SessionDuration = TimeSpan.FromMilliseconds(e.SessionDuration);
            this.Stats.TotalInputBytes = e.TotalInputBytes;
            this.Stats.TotalOutputBytes = e.TotalOutputBytes;
            this.Stats.CurrentFileSize = e.CurrentFileSize;
            this.Stats.SessionMaxTimestamp = TimeSpan.FromMilliseconds(e.SessionMaxTimestamp);
            this.Stats.FileMaxTimestamp = TimeSpan.FromMilliseconds(e.FileMaxTimestamp);
            this.Stats.AddedDuration = e.AddedDuration;
            this.Stats.PassedTime = e.PassedTime;
            this.Stats.DurationRatio = e.DurationRatio;
            this.Stats.InputVideoBytes = e.InputVideoBytes;
            this.Stats.InputAudioBytes = e.InputAudioBytes;
            this.Stats.OutputVideoFrames = e.OutputVideoFrames;
            this.Stats.OutputAudioFrames = e.OutputAudioFrames;
            this.Stats.OutputVideoBytes = e.OutputVideoBytes;
            this.Stats.OutputAudioBytes = e.OutputAudioBytes;
            this.Stats.TotalInputVideoBytes = e.TotalInputVideoBytes;
            this.Stats.TotalInputAudioBytes = e.TotalInputAudioBytes;
            this.Stats.TotalOutputVideoFrames = e.TotalOutputVideoFrames;
            this.Stats.TotalOutputAudioFrames = e.TotalOutputAudioFrames;
            this.Stats.TotalOutputVideoBytes = e.TotalOutputVideoBytes;
            this.Stats.TotalOutputAudioBytes = e.TotalOutputAudioBytes;
            this.RecordingStats?.Invoke(this, e);
        }

        private void RecordTask_RecordFileOpening(object? sender, RecordFileOpeningEventArgs e) => this.RecordFileOpening?.Invoke(this, e);

        private void RecordTask_RecordFileClosed(object? sender, RecordFileClosedEventArgs e) => this.RecordFileClosed?.Invoke(this, e);

        private void RecordTask_RecordSessionEnded(object? sender, EventArgs e)
        {
            var args = new RecordSessionEndedEventArgs
            {
                SessionId = this.recordTask?.SessionId ?? Guid.Empty,
            };
            this.RecordSessionEnded?.Invoke(this, args);
            this.recordTask = null;
        }

        protected void SetField<T>(ref T location, T value, [CallerMemberName] string? propertyName = null)
        {
            if (!EqualityComparer<T>.Default.Equals(location, value))
            {
                location = value;
                if (propertyName is not null)
                {
                    this.OnPropertyChanged(propertyName);
                }
            }
        }

        protected void OnPropertyChanged(string propertyName) => this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

        protected virtual void Dispose(bool disposing)
        {
            if (!this.disposedValue)
            {
                this.disposedValue = true;
                if (disposing)
                {
                    this.scope.Dispose();
                }
            }
        }

        public void Dispose()
        {
            this.Dispose(disposing: true);
            GC.SuppressFinalize(this);
        }
    }
}
