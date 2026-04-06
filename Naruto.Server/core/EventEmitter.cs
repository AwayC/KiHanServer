namespace Naruto.Server.Core;

public static class EventCenter
{
    private static readonly Dictionary<string, Action<object[]>> _events = new();

    public static void On(string eventName, Action<object[]> handler)
    {
        if (!_events.ContainsKey(eventName))
            _events[eventName] = _ => { };
        
        _events[eventName] += handler;
    }
    public static void Emit(string eventName, params object[] args)
    {
        if (_events.TryGetValue(eventName, out var handler))
        {
            handler.Invoke(args);
        }
    }

    public static void Off(string eventName, Action<object[]> handler)
    {
        if (_events.ContainsKey(eventName))
            _events[eventName] -= handler;
    }
}