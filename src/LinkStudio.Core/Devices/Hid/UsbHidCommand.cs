using HidSharp;

namespace LinkStudio.Core.Devices.Hid
{
    /// <summary>
    /// USB HID 设备命令基类。打开、关闭、发送与故障通知均由同一个 CommandWorker 串行处理。
    /// </summary>
    internal abstract record UsbHidCommand(
        TaskCompletionSource? Completion,
        CancellationToken CancellationToken);

    /// <summary>
    /// 打开指定的 USB HID 设备并启动输入报告读取循环。
    /// </summary>
    internal sealed record OpenUsbHidCommand(
        TaskCompletionSource Completion,
        CancellationToken CancellationToken)
        : UsbHidCommand(Completion, CancellationToken);

    /// <summary>
    /// 关闭 USB HID 设备并冲刷发布缓冲，确保关闭前入队的收发包全部进入总线。
    /// </summary>
    internal sealed record CloseUsbHidCommand(
        TaskCompletionSource Completion)
        : UsbHidCommand(Completion, CancellationToken.None);

    /// <summary>
    /// 发送原始载荷（入队前已复制为独立数组副本），由 PublishWorker 在 TX 包写入总线后填写回执。
    /// </summary>
    internal sealed record SendUsbHidCommand(
        byte[] Payload,
        TaskCompletionSource Completion,
        CancellationToken CancellationToken)
        : UsbHidCommand(Completion, CancellationToken);

    /// <summary>
    /// 读取循环遇到设备断开或 I/O 异常时投递的内部故障命令。
    /// </summary>
    internal sealed record FaultUsbHidCommand(
        HidStream FailedStream,
        Exception Error)
        : UsbHidCommand(null, CancellationToken.None);
}
