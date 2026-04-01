using kcp2k;

namespace Naruto.Server.Network
{
    public static class NetworkConfig
    {
        public static KcpConfig GetDefault()
        {
            return new KcpConfig
            {
                // 1. 基础传输设置
                NoDelay = true,          // 开启无延迟模式
                Interval = 10,           // 内部检查周期 10ms (决定了响应速度)
                FastResend = 2,          // 快速重传模式（跳过多少个 ACK 后重传）
                CongestionWindow = false, // 禁用拥塞窗口（网游通常关闭，追求极致延迟）

                // 2. 缓冲区与窗口大小
                // 默认 32 太小，建议针对游戏业务调大
                SendWindowSize = 4096,
                ReceiveWindowSize = 4096,

                // 3. 超时与重传
                Timeout = 5000,         // 5秒没收到包判定为掉线
                MaxRetransmits = 20,     // 最大重传次数

                // 4. 物理层设置
                // MTU 必须与客户端严格一致，通常 1200 左右比较安全（防拆包）
                Mtu = 1200 
            };
        }
    }
}