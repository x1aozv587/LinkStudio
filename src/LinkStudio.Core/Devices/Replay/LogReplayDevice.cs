using System.Threading.Channels;
using LinkStudio.Core.Bus;
using Serilog;

namespace LinkStudio.Core.Devices.Replay
{
    /// <summary>
    /// 基于历史日志文件的只读回放数据源（实现 ICommunicationDevice）。
    /// 与 SerialPortDevice / VirtualMcuDevice / UsbHidDevice 保持一致的三 Worker 队列架构：
    /// 1. CommandWorker 串行处理 Open / Close / Play / Pause / Seek / SetSpeed / SetLoop；
    /// 2. PlaybackLoop 按帧时间戳节奏读取日志帧并写入有界发布缓冲；
    /// 3. PublishWorker 按顺序将回放包写入 RawDataBus，隔离慢订阅者背压。
    /// </summary>
    public sealed partial class LogReplayDevice : ICommunicationDevice
    {
        private const int CommandCapacity = 128;
        private const int PublishBufferCapacity = 4096;

        private readonly IRawDataBus _dataBus;
        private readonly IReadOnlyList<ReplayFrame> _frames;
        private readonly Channel<LogReplayCommand> _commands;
        private readonly Channel<PublishItem> _publishBuffer;
        private readonly Task _commandWorker;
        private readonly Task _publishWorker;
        private readonly object _stateGate = new();
        private readonly object _disposeGate = new();
        private readonly SemaphoreSlim _signal = new(0, int.MaxValue);

        private CancellationTokenSource? _loopCts;
        private Task? _loopTask;
        private Task? _disposeTask;
        private int _isOpen;
        private int _disposeStarted;
        private bool _isPlaying;
        private bool _loop;
        private double _speed = 1.0;
        private int _currentIndex;

        public LogReplayDevice(IRawDataBus dataBus, string displayName, IReadOnlyList<ReplayFrame> frames)
        {
            _dataBus = dataBus ?? throw new ArgumentNullException(nameof(dataBus));
            Name = string.IsNullOrWhiteSpace(displayName) ? "日志回放" : displayName.Trim();
            _frames = frames ?? throw new ArgumentNullException(nameof(frames));

            // 禁用同步延续，避免消费者在调用方线程栈上同步执行。
            _commands = Channel.CreateBounded<LogReplayCommand>(new BoundedChannelOptions(CommandCapacity)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.Wait,
                AllowSynchronousContinuations = false
            });

            _publishBuffer = Channel.CreateBounded<PublishItem>(new BoundedChannelOptions(PublishBufferCapacity)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.Wait,
                AllowSynchronousContinuations = false
            });

            _commandWorker = Task.Run(CommandWorkerAsync);
            _publishWorker = Task.Run(PublishWorkerAsync);
        }

        public string Id => "log-replay-1";

        public string Name { get; }

        public ChannelKind Kind => ChannelKind.LogReplay;

        public bool IsOpen => Volatile.Read(ref _isOpen) == 1;

        public int TotalFrames => _frames.Count;

        public int CurrentIndex
        {
            get { lock (_stateGate) { return _currentIndex; } }
        }

        public bool IsPlaying
        {
            get { lock (_stateGate) { return _isPlaying; } }
        }

        public double Speed
        {
            get { lock (_stateGate) { return _speed; } }
        }

        public bool Loop
        {
            get { lock (_stateGate) { return _loop; } }
            set
            {
                if (Volatile.Read(ref _disposeStarted) == 1)
                {
                    return;
                }

                _commands.Writer.TryWrite(new SetLoopLogReplayCommand(value));
            }
        }

        public event Action? ProgressChanged;

        public Task OpenAsync(CancellationToken ct = default)
        {
            ThrowIfDisposing();
            ct.ThrowIfCancellationRequested();

            var completion = CreateCompletion();
            return EnqueueAndWaitAsync(new OpenLogReplayCommand(completion, ct), completion, ct);
        }

        public Task CloseAsync()
        {
            ThrowIfDisposing();

            var completion = CreateCompletion();
            return EnqueueAndWaitAsync(new CloseLogReplayCommand(completion), completion, CancellationToken.None);
        }

        public Task SendAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default)
        {
            throw new NotSupportedException("日志回放为只读数据源，不支持发送数据。");
        }

        public void Play()
        {
            ThrowIfDisposing();
            _commands.Writer.TryWrite(new PlayLogReplayCommand());
        }

        public void Pause()
        {
            if (Volatile.Read(ref _disposeStarted) == 1)
            {
                return;
            }

            _commands.Writer.TryWrite(new PauseLogReplayCommand());
        }

        public void Seek(int frameIndex)
        {
            if (Volatile.Read(ref _disposeStarted) == 1)
            {
                return;
            }

            _commands.Writer.TryWrite(new SeekLogReplayCommand(frameIndex));
        }

        public void SetSpeed(double speed)
        {
            if (Volatile.Read(ref _disposeStarted) == 1)
            {
                return;
            }

            _commands.Writer.TryWrite(new SetSpeedLogReplayCommand(speed));
        }

        public ValueTask DisposeAsync()
        {
            Task disposeTask;
            lock (_disposeGate)
            {
                if (_disposeTask is null)
                {
                    Volatile.Write(ref _disposeStarted, 1);
                    _disposeTask = DisposeCoreAsync();
                }

                disposeTask = _disposeTask;
            }

            return new ValueTask(disposeTask);
        }

        private async Task DisposeCoreAsync()
        {
            _commands.Writer.TryComplete();
            try
            {
                await _commandWorker.ConfigureAwait(false);
            }
            catch (Exception error)
            {
                Log.Debug(error, "释放 LogReplayDevice 时 CommandWorker 退出异常");
            }

            _publishBuffer.Writer.TryComplete();
            try
            {
                await _publishWorker.ConfigureAwait(false);
            }
            catch (Exception error)
            {
                Log.Debug(error, "释放 LogReplayDevice 时 PublishWorker 退出异常");
            }

            _signal.Dispose();
        }

        private async Task EnqueueAndWaitAsync(
            LogReplayCommand command,
            TaskCompletionSource completion,
            CancellationToken ct)
        {
            try
            {
                await _commands.Writer.WriteAsync(command, ct).ConfigureAwait(false);
            }
            catch (ChannelClosedException)
            {
                throw new ObjectDisposedException(nameof(LogReplayDevice));
            }

            await completion.Task.WaitAsync(ct).ConfigureAwait(false);
        }

        private void ThrowIfDisposing()
        {
            if (Volatile.Read(ref _disposeStarted) == 1)
            {
                throw new ObjectDisposedException(nameof(LogReplayDevice));
            }
        }

        private static TaskCompletionSource CreateCompletion() =>
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
