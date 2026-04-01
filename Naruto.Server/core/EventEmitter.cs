namespace Naruto.Server.Core;

/// <summary>
/// 全局通用事件中心
/// </summary>
public static class EventCenter
{
    // 使用委托字典存储回调：事件名 -> 回调列表
    private static readonly Dictionary<string, Action<object[]>> _events = new();

    /// <summary>
    /// 订阅事件 (类似 C++ 的 on)
    /// </summary>
    public static void On(string eventName, Action<object[]> handler)
    {
        if (!_events.ContainsKey(eventName))
            _events[eventName] = _ => { };
        
        _events[eventName] += handler;
    }

    /// <summary>
    /// 触发事件 (类似 C++ 的 emit)
    /// </summary>
    public static void Emit(string eventName, params object[] args)
    {
        if (_events.TryGetValue(eventName, out var handler))
        {
            handler.Invoke(args);
        }
    }

    /// <summary>
    /// 取消订阅
    /// </summary>
    public static void Off(string eventName, Action<object[]> handler)
    {
        if (_events.ContainsKey(eventName))
            _events[eventName] -= handler;
    }
}