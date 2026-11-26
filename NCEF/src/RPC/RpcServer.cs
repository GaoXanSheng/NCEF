using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO.MemoryMappedFiles;
using System.Reflection;
using System.Text;
using System.Threading;
using log4net;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace NCEF.RPC
{
    public class RpcServer<T> : IDisposable
    {
        private static readonly ILog Log = LogManager.GetLogger(typeof(RpcServer<T>));

        private const string PREFIX_RPC_MAP = "NCEF_RPC_";
        private const string PREFIX_REQ_EVENT = "NCEF_REQ_";
        private const string PREFIX_EVT_MAP = "NCEF_EVT_";
        private const string PREFIX_EVT_READY = "NCEF_EVT_READY_";

        private const int RPC_MAP_SIZE = 1024 * 1024 * 2;
        private const int EVT_MAP_SIZE = 1024 * 1024;
        private const int SLOT_SIZE = 65536;
        private const int SLOTS = 15;
        private const int HEADER = 8;
        private const int SLOT_PAYLOAD = SLOT_SIZE - 4;

        private const int IDLE_WAIT_MS = 200;
        private const string REPLY_METHOD = "__REPLY__";
        private const string ERROR_KEY = "__error__";

        private readonly T _impl;
        private readonly MemoryMappedFile _rpcMmf;
        private readonly MemoryMappedViewAccessor _rpcAccessor;
        private readonly MemoryMappedFile _evtMmf;
        private readonly MemoryMappedViewAccessor _evtAccessor;
        private readonly EventWaitHandle _reqEvt;
        private readonly EventWaitHandle _evtDataReady;
        private readonly object _evtLock = new object();
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();
        private volatile bool _disposed;
        private int _tail;
        private long _dropped;

        public RpcServer(string rpcId, T implementation)
        {
            _impl = implementation;

            _rpcMmf = MemoryMappedFile.CreateOrOpen(PREFIX_RPC_MAP + rpcId, RPC_MAP_SIZE);
            _rpcAccessor = _rpcMmf.CreateViewAccessor();
            _evtMmf = MemoryMappedFile.CreateOrOpen(PREFIX_EVT_MAP + rpcId, EVT_MAP_SIZE);
            _evtAccessor = _evtMmf.CreateViewAccessor();
            _reqEvt = new EventWaitHandle(false, EventResetMode.AutoReset, PREFIX_REQ_EVENT + rpcId);
            _evtDataReady = new EventWaitHandle(false, EventResetMode.AutoReset, PREFIX_EVT_READY + rpcId);

            _tail = _rpcAccessor.ReadInt32(4);

            var thread = new Thread(ListenLoop) { IsBackground = true, Name = "NCEF-Rpc-" + rpcId };
            thread.Start();

            Log.Info($"[RPC Server] Started for ID: {rpcId}");
        }

        public void SendEvent(string method, params object[] args)
        {
            Enqueue(new RpcPacket { Method = method, Args = args });
        }

        private void WriteReply(long id, object result)
        {
            Enqueue(new RpcPacket { Method = REPLY_METHOD, Args = new object[] { id, result } });
        }

        private void Enqueue(RpcPacket packet)
        {
            if (_disposed) return;

            byte[] data = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(packet));
            if (data.Length > SLOT_PAYLOAD)
            {
                Log.Error($"[RPC Server] Event too large, dropped: {packet.Method} ({data.Length})");
                return;
            }

            lock (_evtLock)
            {
                int head = _evtAccessor.ReadInt32(0);
                int tail = _evtAccessor.ReadInt32(4);
                if ((uint)(head - tail) >= SLOTS)
                {
                    _dropped++;
                    if (_dropped % 100 == 1)
                        Log.Warn($"[RPC Server] Event ring full, dropped {_dropped} (last: {packet.Method})");
                    return;
                }

                long off = HEADER + (long)((uint)head % SLOTS) * SLOT_SIZE;
                _evtAccessor.Write(off, data.Length);
                _evtAccessor.WriteArray(off + 4, data, 0, data.Length);
                _evtAccessor.Write(0, head + 1);
                _evtDataReady.Set();
            }
        }

        private void ListenLoop()
        {
            while (!_cts.IsCancellationRequested && !_disposed)
            {
                if (!_reqEvt.WaitOne(IDLE_WAIT_MS)) continue;
                try
                {
                    Drain();
                }
                catch (ObjectDisposedException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    Log.Error("[RPC Server] Drain failed", ex);
                }
            }
        }

        private void Drain()
        {
            int head = _rpcAccessor.ReadInt32(0);
            while (_tail != head)
            {
                long off = HEADER + (long)((uint)_tail % SLOTS) * SLOT_SIZE;
                int len = _rpcAccessor.ReadInt32(off);
                if (len <= 0 || len > SLOT_PAYLOAD)
                {
                    Log.Error($"[RPC Server] Bad frame len={len}, resyncing to head");
                    _tail = head;
                    _rpcAccessor.Write(4, _tail);
                    return;
                }

                byte[] data = new byte[len];
                _rpcAccessor.ReadArray(off + 4, data, 0, len);
                _tail++;
                _rpcAccessor.Write(4, _tail);

                Handle(Encoding.UTF8.GetString(data));
                head = _rpcAccessor.ReadInt32(0);
            }
        }

        private void Handle(string json)
        {
            RpcPacket req;
            try
            {
                req = JsonConvert.DeserializeObject<RpcPacket>(json);
            }
            catch (Exception ex)
            {
                Log.Error($"[RPC Server] Bad packet: {ex.Message}");
                return;
            }

            if (req == null) return;

            object result;
            try
            {
                result = Invoke(req);
            }
            catch (Exception ex)
            {
                if (req.Id != 0) WriteReply(req.Id, new Dictionary<string, object> { { ERROR_KEY, ex.Message } });
                Log.Error($"[RPC Server] Invoke failed [{req.Method}]", ex);
                return;
            }

            if (req.Id != 0) WriteReply(req.Id, result);
        }

        private object Invoke(RpcPacket req)
        {
            MethodInfo method = typeof(T).GetMethod(req.Method);
            if (method == null) throw new MissingMethodException(typeof(T).Name, req.Method);

            ParameterInfo[] parameters = method.GetParameters();
            return method.Invoke(_impl, BuildArgs(req.Args, parameters));
        }

        private static object[] BuildArgs(object[] raw, ParameterInfo[] parameters)
        {
            object[] args = new object[parameters.Length];
            for (int i = 0; i < parameters.Length; i++)
            {
                object value = raw != null && i < raw.Length ? raw[i] : null;
                args[i] = value == null && parameters[i].HasDefaultValue
                    ? parameters[i].DefaultValue
                    : Coerce(value, parameters[i].ParameterType);
            }
            return args;
        }

        private static object Coerce(object value, Type target)
        {
            if (value == null) return target.IsValueType ? Activator.CreateInstance(target) : null;
            if (target.IsInstanceOfType(value)) return value;
            if (value is JObject jo) return jo.ToObject(target);
            if (value is JArray ja) return ja.ToObject(target);
            if (target == typeof(float)) return Convert.ToSingle(value, CultureInfo.InvariantCulture);
            if (target == typeof(double)) return Convert.ToDouble(value, CultureInfo.InvariantCulture);
            return Convert.ChangeType(value, target, CultureInfo.InvariantCulture);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            _cts.Cancel();
            try { _reqEvt.Set(); } catch (ObjectDisposedException) { }
            Thread.Sleep(50);

            _rpcAccessor?.Dispose();
            _rpcMmf?.Dispose();
            _reqEvt?.Dispose();

            _evtAccessor?.Dispose();
            _evtMmf?.Dispose();
            _evtDataReady?.Dispose();

            _cts.Dispose();
        }

        private class RpcPacket
        {
            public string Method { get; set; }
            public object[] Args { get; set; }
            public long Id { get; set; }
        }
    }
}
