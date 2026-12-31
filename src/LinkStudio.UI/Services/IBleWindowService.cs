namespace LinkStudio.UI.Services
{
    /// <summary>
    /// 独立蓝牙 BLE 调试窗口与广播详情窗口服务（桌面端支持独立窗口与贴回主窗，浏览器模式降级不可用）。
    /// </summary>
    public interface IBleWindowService
    {
        bool IsSupported { get; }

        bool IsOpen { get; }

        event Action? Changed;

        /// <summary>
        /// 用户主动点击「回到主窗」时触发（保持当前 BLE 连接不中断）。
        /// </summary>
        event Action? DockedToMain;

        void OpenOrActivate();

        /// <summary>
        /// 为指定设备打开或激活独立的广播包（LKV）解析窗口（非模态，可与主列表并排查看或对比多台设备）。
        /// </summary>
        void OpenAdvInspector(ulong address, string displayTitle);

        /// <summary>
        /// 打开或激活独立的 BLE 数据包（HEX + ASCII / MTU 分片）明细窗口（非模态，单击主日志行可实时切换内容）。
        /// </summary>
        void OpenPacketInspector(long logId);

        /// <summary>
        /// 关闭独立 BLE 主窗口并将 BLE 贴回主窗口（保持蓝牙连接不断开）。
        /// </summary>
        void DockToMain();

        /// <summary>
        /// 关闭全部独立 BLE 窗口并停止扫描/断开连接。
        /// </summary>
        void Close();
    }
}
