using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipelines;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Timers;
using BililiveRecorder.Core.Event;
using BililiveRecorder.Core.ProcessingRules;
using BililiveRecorder.Flv;
using BililiveRecorder.Flv.Parser;
using BililiveRecorder.Flv.Pipeline;
using BililiveRecorder.Flv.Pipeline.Actions;
using Microsoft.Extensions.DependencyInjection;
using Serilog;

namespace BililiveRecorder.Core.Recording
{
    internal class DownloaderRecordTask : IRecordTask
    {
        internal class WriterTargetProvider : IFlvWriterTargetProvider
        {
            private readonly DownloaderRecordTask task;
            private readonly string dstPath;
            private int partIndex;
            private string last_path = string.Empty;

            public WriterTargetProvider(DownloaderRecordTask task, string dstPath)
            {
                this.task = task ?? throw new ArgumentNullException(nameof(task));
                this.dstPath = dstPath ?? throw new ArgumentNullException(nameof(dstPath));
            }

            public (Stream stream, object? state) CreateOutputStream()
            {
                var directoryName = Path.GetDirectoryName(this.dstPath);
                var fileNameWithoutExtension = Path.GetFileNameWithoutExtension(this.dstPath);
                var extension = Path.GetExtension(this.dstPath);
                var path = Path.Combine(directoryName, $"{fileNameWithoutExtension}_PART{this.partIndex:D3}{extension}");
                this.partIndex++;
                try
                {
                    if (!string.IsNullOrEmpty(directoryName))
                        Directory.CreateDirectory(directoryName);
                }
                catch (Exception)
                {
                }
                this.last_path = path;
                this.task.logger.Information("创建录制文件 '{Path}'", path);
                var stream = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.Read | FileShare.Delete);
                return (stream, null);
            }

            public Stream CreateAccompanyingTextLogStream() => Console.OpenStandardOutput();
        }

        protected readonly IDownloader downloader;
        protected readonly ILogger logger;

        private readonly IFlvTagReaderFactory flvTagReaderFactory;
        private readonly ITagGroupReaderFactory tagGroupReaderFactory;
        private readonly IFlvProcessingContextWriterFactory writerFactory;
        private readonly ProcessingDelegate pipeline;
        private readonly IFlvWriterTargetProvider targetProvider;
        private readonly StatsRule statsRule;
        private readonly SplitRule splitFileRule;

        private readonly FlvProcessingContext context = new FlvProcessingContext();
        private readonly IDictionary<object, object?> session = new Dictionary<object, object?>();
        private readonly CancellationTokenSource cts = new CancellationTokenSource();
        private readonly CancellationToken ct;
        private readonly System.Timers.Timer timer = new System.Timers.Timer(2000.0);
        private readonly object ioStatsLock = new object();

        private int ioNetworkDownloadedBytes;
        private readonly Stopwatch ioDiskStopwatch = new Stopwatch();
        private readonly object ioDiskStatsLock = new object();
        private TimeSpan ioDiskWriteDuration;
        private int ioDiskWrittenBytes;
        private DateTimeOffset ioStatsLastTrigger;
        private TimeSpan durationSinceNoDataReceived;
        private bool timeoutTriggered;
        private string? streamHost;

        private ITagGroupReader? reader;
        private IFlvProcessingContextWriter? writer;

        public Guid SessionId => throw new NotImplementedException();

        public int Qn => 0;

        public event EventHandler<IOStatsEventArgs>? IOStats;
        public event EventHandler<RecordingStatsEventArgs>? RecordingStats;
        public event EventHandler<RecordFileOpeningEventArgs>? RecordFileOpening;
        public event EventHandler<RecordFileClosedEventArgs>? RecordFileClosed;
        public event EventHandler? RecordSessionEnded;

        public DownloaderRecordTask(
            IDownloader downloader,
            ILogger logger,
            IProcessingPipelineBuilder builder,
            IFlvTagReaderFactory flvTagReaderFactory,
            ITagGroupReaderFactory tagGroupReaderFactory,
            IFlvProcessingContextWriterFactory writerFactory)
        {
            this.downloader = downloader ?? throw new ArgumentNullException(nameof(downloader));
            this.logger = (logger ?? throw new ArgumentNullException(nameof(logger))).ForContext<DownloaderRecordTask>();
            this.flvTagReaderFactory = flvTagReaderFactory ?? throw new ArgumentNullException(nameof(flvTagReaderFactory));
            this.tagGroupReaderFactory = tagGroupReaderFactory ?? throw new ArgumentNullException(nameof(tagGroupReaderFactory));
            this.writerFactory = writerFactory ?? throw new ArgumentNullException(nameof(writerFactory));
            if (builder is null)
                throw new ArgumentNullException(nameof(builder));

            this.statsRule = new StatsRule();
            this.splitFileRule = new SplitRule();
            this.ct = this.cts.Token;

            this.statsRule.StatsUpdated += this.StatsRule_StatsUpdated;

            this.pipeline = builder
                .ConfigureServices(services => services.AddSingleton(new ProcessingPipelineSettings
                {
                    SplitOnScriptTag = downloader.DownloaderConfig.SplitOnScriptTag,
                    DisableSplitOnH264AnnexB = downloader.DownloaderConfig.DisableSplitOnH264AnnexB,
                }))
                .AddRule(this.statsRule)
                .AddRule(this.splitFileRule)
                .AddDefaultRules()
                .AddRemoveFillerDataRule()
                .Build();

            this.targetProvider = new WriterTargetProvider(this, downloader.DownloaderConfig.OutputPath);
            this.timer.Elapsed += this.Timer_Elapsed_TriggerIOStats;
        }

        void IRecordTask.SplitOutput() => this.splitFileRule.SetSplitBeforeFlag();

        void IRecordTask.RequestStop() => this.cts.Cancel();

        public async Task StartAsync()
        {
            var stream = await this.GetStreamAsync(this.downloader.DownloaderConfig.Url, 5000).ConfigureAwait(false);
            this.ioStatsLastTrigger = DateTimeOffset.UtcNow;
            this.durationSinceNoDataReceived = TimeSpan.Zero;

            this.ct.Register(state =>
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        if (state is WeakReference<Stream> weakRef && weakRef.TryGetTarget(out var target))
                        {
                            await Task.Delay(1000).ConfigureAwait(false);
                            await target.DisposeAsync().ConfigureAwait(false);
                        }
                    }
                    catch (Exception)
                    {
                    }
                });
            }, new WeakReference<Stream>(stream), useSynchronizationContext: false);

            await this.StartRecordingLoop(stream).ConfigureAwait(false);
        }

        protected async Task<Stream> GetStreamAsync(string fullUrl, int timeout)
        {
            var client = this.CreateHttpClient();
            var streamHostInfoBuilder = new StringBuilder();
            while (true)
            {
                var originalUri = new Uri(fullUrl);
                var request = new HttpRequestMessage(HttpMethod.Get, originalUri);
                streamHostInfoBuilder.Append(originalUri.Host);
                var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, new CancellationTokenSource(timeout).Token).ConfigureAwait(false);
                switch (response.StatusCode)
                {
                    case HttpStatusCode.OK:
                        this.logger.Information("开始接收直播流");
                        this.streamHost = originalUri.Host;
                        return await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
                    case HttpStatusCode.MovedPermanently:
                    case HttpStatusCode.Found:
                        break;
                    default:
                        throw new Exception($"尝试下载直播流时服务器返回了 ({response.StatusCode}){response.ReasonPhrase}");
                }
                fullUrl = new Uri(originalUri, response.Headers.Location).ToString();
                this.logger.Debug("跳转到 {Url}, 原文本 {Location}", fullUrl, response.Headers.Location.OriginalString);
                response.Dispose();
                streamHostInfoBuilder.Append('\n');
            }
        }

        private HttpClient CreateHttpClient()
        {
            var handler = new HttpClientHandler
            {
                UseCookies = false,
                UseDefaultCredentials = false,
                UseProxy = this.downloader.DownloaderConfig.UseSystemProxy || !string.IsNullOrWhiteSpace(this.downloader.DownloaderConfig.Proxy),
            };
            if (!string.IsNullOrWhiteSpace(this.downloader.DownloaderConfig.Proxy))
            {
                handler.Proxy = new WebProxy(this.downloader.DownloaderConfig.Proxy);
            }
            var client = new HttpClient(handler)
            {
                Timeout = TimeSpan.FromMilliseconds(10000.0),
            };
            var headers = client.DefaultRequestHeaders;
            if (!string.IsNullOrWhiteSpace(this.downloader.DownloaderConfig.Cookie))
            {
                headers.Add("Cookie", this.downloader.DownloaderConfig.Cookie);
            }
            if (this.downloader.DownloaderConfig.DownloadHeaders is not null)
            {
                foreach (var header in this.downloader.DownloaderConfig.DownloadHeaders)
                {
                    var parts = header.Split(new[] { ':' }, 2);
                    if (parts.Length == 2)
                    {
                        var name = parts[0].Trim();
                        var value = parts[1].Trim();
                        if (!headers.TryAddWithoutValidation(name, value))
                        {
                            this.logger.Warning("无法添加请求头：{HeaderName}:{HeaderValue}", name, value);
                        }
                    }
                    else
                    {
                        this.logger.Warning("下载请求头格式错误：{Header}", header);
                    }
                }
            }
            return client;
        }

        protected async Task StartRecordingLoop(Stream stream)
        {
            var pipe = new Pipe(new PipeOptions(useSynchronizationContext: false));
            this.reader = this.tagGroupReaderFactory.CreateTagGroupReader(this.flvTagReaderFactory.CreateFlvTagReader(pipe.Reader));
            this.writer = this.writerFactory.CreateWriter(this.targetProvider, this.downloader.DownloaderConfig.AllowMissingHeader);

            var fillTask = this.FillPipeAsync(stream, pipe.Writer);
            var loopTask = this.RecordingLoopAsync();
            await Task.WhenAll(fillTask, loopTask).ConfigureAwait(false);
        }

        private async Task FillPipeAsync(Stream stream, PipeWriter writer)
        {
            this.timer.Start();
            Exception? exception = null;
            try
            {
                while (!this.ct.IsCancellationRequested)
                {
                    var memory = writer.GetMemory(1024);
                    try
                    {
                        var read = await stream.ReadAsync(memory, this.ct).ConfigureAwait(false);
                        if (read == 0)
                            break;
                        writer.Advance(read);
                        Interlocked.Add(ref this.ioNetworkDownloadedBytes, read);
                    }
                    catch (Exception ex)
                    {
                        exception = ex;
                        break;
                    }

                    if ((await writer.FlushAsync(this.ct).ConfigureAwait(false)).IsCompleted)
                        break;
                }
            }
            finally
            {
                this.timer.Stop();
                await stream.DisposeAsync().ConfigureAwait(false);
                await writer.CompleteAsync(exception).ConfigureAwait(false);
            }
        }

        private async Task RecordingLoopAsync()
        {
            try
            {
                if (this.reader is null || this.writer is null)
                    return;

                while (!this.ct.IsCancellationRequested)
                {
                    var action = await this.reader.ReadGroupAsync(this.ct).ConfigureAwait(false);
                    if (action is null)
                        break;

                    this.context.Reset(action, this.session);
                    this.pipeline(this.context);
                    if (this.context.Comments.Count > 0)
                    {
                        this.logger.Debug("修复逻辑输出 {@Comments}", this.context.Comments);
                    }
                    this.ioDiskStopwatch.Restart();
                    var bytesWritten = await this.writer.WriteAsync(this.context).ConfigureAwait(false);
                    this.ioDiskStopwatch.Stop();
                    lock (this.ioDiskStatsLock)
                    {
                        this.ioDiskWriteDuration += this.ioDiskStopwatch.Elapsed;
                        this.ioDiskWrittenBytes += bytesWritten;
                    }
                    this.ioDiskStopwatch.Reset();

                    if (this.context.Actions.FirstOrDefault(x => x is PipelineDisconnectAction) is PipelineDisconnectAction disconnect)
                    {
                        this.logger.Information("修复系统断开录制：{Reason}", disconnect.Reason);
                        break;
                    }
                }
            }
            catch (UnsupportedCodecException ex)
            {
                this.logger.Warning(ex, "不支持此直播流的视频编码格式（只支持 H.264），本场直播不再自动启动录制。");
            }
            catch (OperationCanceledException ex)
            {
                this.logger.Debug(ex, "录制被取消");
            }
            catch (IOException ex)
            {
                this.logger.Warning(ex, "录制时发生IO错误");
            }
            catch (Exception ex)
            {
                this.logger.Warning(ex, "录制时发生了错误");
            }
            finally
            {
                this.reader?.Dispose();
                this.reader = null;
                this.writer?.Dispose();
                this.writer = null;
                this.logger.Information("录制结束");
            }
        }

        private void StatsRule_StatsUpdated(object? sender, RecordingStatsEventArgs e)
        {
            var maxDuration = this.downloader.DownloaderConfig.MaxDuration;
            var maxSize = this.downloader.DownloaderConfig.MaxSize;

            if (maxDuration.HasValue && maxDuration.Value > 0.0 && e.FileMaxTimestamp > maxDuration.Value * 60.0 * 1000.0)
            {
                this.splitFileRule.SetSplitBeforeFlag();
            }

            if (maxSize.HasValue && maxSize.Value > 0.0 && (e.CurrentFileSize + e.OutputVideoBytes * 1.1 + e.OutputAudioBytes) / 1048576.0 > maxSize.Value)
            {
                this.splitFileRule.SetSplitBeforeFlag();
            }

            this.OnRecordingStats(e);
        }

        private void Timer_Elapsed_TriggerIOStats(object? sender, ElapsedEventArgs e)
        {
            int downloaded;
            DateTimeOffset now;
            DateTimeOffset last;
            TimeSpan interval;
            TimeSpan diskWriteDuration;
            int diskWritten;

            lock (this.ioStatsLock)
            {
                downloaded = Interlocked.Exchange(ref this.ioNetworkDownloadedBytes, 0);
                now = DateTimeOffset.UtcNow;
                last = this.ioStatsLastTrigger;
                this.ioStatsLastTrigger = now;
                interval = now - last;
                this.durationSinceNoDataReceived = downloaded > 0 ? TimeSpan.Zero : this.durationSinceNoDataReceived + interval;
                lock (this.ioDiskStatsLock)
                {
                    diskWriteDuration = this.ioDiskWriteDuration;
                    diskWritten = this.ioDiskWrittenBytes;
                    this.ioDiskWriteDuration = TimeSpan.Zero;
                    this.ioDiskWrittenBytes = 0;
                }
            }

            var networkMbps = downloaded * (8.0 / 1048576.0) / interval.TotalSeconds;
            var diskMBps = diskWritten / 1048576.0 / (diskWriteDuration.TotalSeconds > 0.0 ? diskWriteDuration.TotalSeconds : 1.0);

            this.OnIOStats(new IOStatsEventArgs
            {
                StreamHost = this.streamHost,
                NetworkBytesDownloaded = downloaded,
                Duration = interval,
                StartTime = last,
                EndTime = now,
                NetworkMbps = networkMbps,
                DiskBytesWritten = diskWritten,
                DiskWriteDuration = diskWriteDuration,
                DiskMBps = diskMBps,
            });

            if (!this.timeoutTriggered && this.durationSinceNoDataReceived.TotalMilliseconds > this.downloader.DownloaderConfig.TimingWatchdogTimeout)
            {
                this.timeoutTriggered = true;
                this.logger.Warning("检测到录制卡住，可能是网络或硬盘原因，将会主动断开连接");
                this.cts.Cancel();
            }
        }

        protected void OnIOStats(IOStatsEventArgs e) => this.IOStats?.Invoke(this, e);

        protected void OnRecordingStats(RecordingStatsEventArgs e) => this.RecordingStats?.Invoke(this, e);

        protected void OnRecordFileOpening(RecordFileOpeningEventArgs e) => this.RecordFileOpening?.Invoke(this, e);

        protected void OnRecordFileClosed(RecordFileClosedEventArgs e) => this.RecordFileClosed?.Invoke(this, e);

        protected void OnRecordSessionEnded(EventArgs e) => this.RecordSessionEnded?.Invoke(this, e);
    }
}
