using LinkStudio.Core.Bus;
using Serilog;

namespace LinkStudio.Core.Devices.Hid
{
    /// <summary>
    /// USB HID 数据发布部分。命令 Worker 与读取循环负责入队数据包，发布 Worker 负责按序写入 RawDataBus。
    /// </summary>
    public sealed partial class UsbHidDevice
    {
        private uint _txSeqNo;
        private uint _rxSeqNo;

        /// <summary>
        /// Packet 为空表示关闭时的冲刷标记；Completion 用于通知发送或关闭操作的等待方。
        /// </summary>
        private readonly record struct PublishItem(
            RawDataPacket? Packet,
            TaskCompletionSource? Completion,
            CancellationToken CancellationToken);

        private async Task QueuePacketAsync(
            PacketDirection direction,
            ReadOnlyMemory<byte> payload,
            TaskCompletionSource? completion,
            CancellationToken enqueueCt,
            CancellationToken? publishCt = null)
        {
            var seq = direction == PacketDirection.Tx
                ? Interlocked.Increment(ref _txSeqNo)
                : Interlocked.Increment(ref _rxSeqNo);

            var packet = new RawDataPacket(
                ChannelId: Id,
                ChannelKind: Kind,
                Direction: direction,
                TimestampMs: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                SeqNo: seq,
                Payload: payload);

            await _publishBuffer.Writer.WriteAsync(
                new PublishItem(packet, completion, publishCt ?? enqueueCt),
                enqueueCt).ConfigureAwait(false);
        }

        private async Task PublishWorkerAsync()
        {
            // 单一消费者逐项发布，保持 RX、TX 和冲刷标记的入队顺序。
            Exception? failure = null;
            try
            {
                await foreach (var item in _publishBuffer.Reader.ReadAllAsync().ConfigureAwait(false))
                {
                    try
                    {
                        item.CancellationToken.ThrowIfCancellationRequested();
                        if (item.Packet is RawDataPacket packet)
                        {
                            await _dataBus.PublishAsync(packet, item.CancellationToken).ConfigureAwait(false);
                        }

                        // Packet 为 null 时是冲刷标记；走到这里说明排在它前面的包均已进入总线。
                        item.Completion?.TrySetResult();
                    }
                    catch (OperationCanceledException) when (item.CancellationToken.IsCancellationRequested)
                    {
                        item.Completion?.TrySetCanceled(item.CancellationToken);
                    }
                    catch (Exception error)
                    {
                        Log.Error(error, "发布 USB HID 数据包到 RawDataBus 失败");
                        item.Completion?.TrySetException(error);
                        failure = error;
                        throw;
                    }
                }
            }
            finally
            {
                if (failure is not null)
                {
                    // 发布失败时关闭写端，使等待空位的生产者也能及时收到异常。
                    _publishBuffer.Writer.TryComplete(failure);
                }

                // 结清剩余回执，避免调用方一直等待已退出的 Worker。
                while (_publishBuffer.Reader.TryRead(out var remaining))
                {
                    if (failure is null)
                    {
                        remaining.Completion?.TrySetCanceled();
                    }
                    else
                    {
                        remaining.Completion?.TrySetException(failure);
                    }
                }
            }
        }
    }
}
