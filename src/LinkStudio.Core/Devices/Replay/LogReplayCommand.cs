namespace LinkStudio.Core.Devices.Replay
{
    /// <summary>
    /// 日志回放设备命令基类。打开、关闭、播放控制与进度调整均由同一个 CommandWorker 串行处理。
    /// </summary>
    internal abstract record LogReplayCommand(
        TaskCompletionSource? Completion,
        CancellationToken CancellationToken);

    /// <summary>
    /// 打开日志回放设备并启动后台回放循环。
    /// </summary>
    internal sealed record OpenLogReplayCommand(
        TaskCompletionSource Completion,
        CancellationToken CancellationToken)
        : LogReplayCommand(Completion, CancellationToken);

    /// <summary>
    /// 关闭日志回放设备并冲刷发布缓冲，确保关闭前入队的回放包全部进入总线。
    /// </summary>
    internal sealed record CloseLogReplayCommand(
        TaskCompletionSource Completion)
        : LogReplayCommand(Completion, CancellationToken.None);

    /// <summary>
    /// 开始或恢复回放。
    /// </summary>
    internal sealed record PlayLogReplayCommand()
        : LogReplayCommand(null, CancellationToken.None);

    /// <summary>
    /// 暂停回放。
    /// </summary>
    internal sealed record PauseLogReplayCommand()
        : LogReplayCommand(null, CancellationToken.None);

    /// <summary>
    /// 将回放游标跳转到指定帧索引。
    /// </summary>
    internal sealed record SeekLogReplayCommand(int FrameIndex)
        : LogReplayCommand(null, CancellationToken.None);

    /// <summary>
    /// 调整回放倍速（0 表示全速瞬间回放，正数限制在 0.1x ~ 50x）。
    /// </summary>
    internal sealed record SetSpeedLogReplayCommand(double Speed)
        : LogReplayCommand(null, CancellationToken.None);

    /// <summary>
    /// 切换是否循环回放。
    /// </summary>
    internal sealed record SetLoopLogReplayCommand(bool Loop)
        : LogReplayCommand(null, CancellationToken.None);
}
