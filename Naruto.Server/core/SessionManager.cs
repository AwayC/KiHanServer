using System.Collections.Concurrent;
using System.Collections.Specialized;
using System.Reflection;
using System.Runtime.Intrinsics.X86;
using Naruto.Server.Network;

namespace Naruto.Server.Core;

public class SessionManager
{
    public static readonly SessionManager Instance = new();
    private readonly ConcurrentDictionary<int, Session> _sessions = new(); // <ConnId, Session>
    private readonly ConcurrentDictionary<int, Session> _uid2Session = new(); // <Uid, Session>

    public Action<Session, BinaryReader>? OnLogicDataAction;

    public void Bind(KcpListener listener)
    {
        listener.OnConnectedAction = (connId) => Accept(connId);
        listener.OnDisconnectedAction = OnDisconnect;
        listener.OnDataAction = OnData;
    }

    public void Accept(int connId)
    {
        Session ss = new Session(connId);
        _sessions[connId] = ss;
        ss.SetOnAttach(OnAttach);
        
        Console.WriteLine($"[SSMGR] Session {connId} created.");
    }
    private void OnDisconnect(int connId)
    {
        if (_sessions.TryRemove(connId, out Session? ss))
        {
            EventCenter.Emit("logout", ss);
            if(ss.Uid != 0)
            {
                _uid2Session.TryRemove(ss.Uid, out _);
            }
            Console.WriteLine($"[SSMGR] Session {connId} removed.");
        }
    }

    private void OnData(int connId, BinaryReader reader)
    {
        // 转发, 现在直接给 RoomManager 处理, 以后可以增加分发器
        var ss = GetSession(connId);

        if (ss != null)
        {
            OnLogicDataAction?.Invoke(ss, reader);
        } else
        {
            Console.WriteLine($"[SSMGR] Received data for unknown session {connId}");
        }
    }

    public int GetSessionCount() => _sessions.Count;

    public Session? GetSession(int connId) => _sessions.GetValueOrDefault(connId);
    public Session? GetSessionByUid(int uid) => _uid2Session.GetValueOrDefault(uid);

    private void OnAttach(Session ss)
    {
        if(_uid2Session.TryGetValue(ss.Uid, out Session? old))
        {
            Console.WriteLine($"[SSMGR] Warning: Uid {ss.Uid} already attached to another session. Overwriting.");
        }
        _uid2Session[ss.Uid] = ss;
    }
}