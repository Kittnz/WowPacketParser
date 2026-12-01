using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using WowPacketParser.Enums;

// Battle.net RPC ("BGS") layer of 1.13.x / 1.14.x / 2.5.x Classic clients: frames are [u16 big endian header size][bgs.protocol.Header][payload],
// the payload is a protobuf message selected by (service hash, method id) of the request header or by the token of the response.
// The message / enum / service tables (BattlenetRpcSchema.Generated.cs) are generated from the server descriptors by tools/bnet/gen_wpp_schema.py.
namespace WowPacketParser.Parsing.Parsers
{
    public sealed class RpcField
    {
        public int Number;
        public string Name;
        public int Type;       // google.protobuf.FieldDescriptorProto.Type
        public char Label;     // O optional, R required, P repeated
        public string TypeName;
    }

    public sealed class RpcMessage
    {
        public string Name;
        public Dictionary<int, RpcField> Fields = new Dictionary<int, RpcField>();
    }

    public sealed class RpcMethod
    {
        public uint Id;
        public string Name;
        public string Input;
        public string Output;
    }

    public sealed class RpcService
    {
        public uint Hash;
        public string Name;
        public Dictionary<uint, RpcMethod> Methods = new Dictionary<uint, RpcMethod>();
    }

    public static partial class BattlenetRpcSchema
    {
        public static readonly Dictionary<string, RpcMessage> Messages = new Dictionary<string, RpcMessage>();
        public static readonly Dictionary<string, Dictionary<int, string>> Enums = new Dictionary<string, Dictionary<int, string>>();
        public static readonly Dictionary<uint, RpcService> Services = new Dictionary<uint, RpcService>();

        static BattlenetRpcSchema()
        {
            LoadTables();
        }

        static partial void LoadTables();

        private static RpcField F(int number, string name, int type, char label, string typeName)
        {
            return new RpcField { Number = number, Name = name, Type = type, Label = label, TypeName = typeName };
        }

        private static RpcMethod M(uint id, string name, string input, string output)
        {
            return new RpcMethod { Id = id, Name = name, Input = input, Output = output };
        }

        private static void Msg(string name, params RpcField[] fields)
        {
            var m = new RpcMessage { Name = name };
            foreach (var f in fields)
                m.Fields[f.Number] = f;
            Messages[name] = m;
        }

        private static void Enum(string name, params object[] namesAndValues)
        {
            var e = new Dictionary<int, string>();
            for (var i = 0; i + 1 < namesAndValues.Length; i += 2)
                e[(int)namesAndValues[i + 1]] = (string)namesAndValues[i];
            Enums[name] = e;
        }

        private static void Svc(uint hash, string name, params RpcMethod[] methods)
        {
            var s = new RpcService { Hash = hash, Name = name };
            foreach (var m in methods)
                s.Methods[m.Id] = m;
            Services[hash] = s;
        }
    }

    // protobuf wire format walker, text output follows the packet dump style ("Name: value", nested messages indented)
    public static class BattlenetRpcDecoder
    {
        public static string ShortName(string fullName)
        {
            var i = fullName.LastIndexOf('.');
            return i < 0 ? fullName : fullName.Substring(i + 1);
        }

        public static ulong ReadVarint(byte[] b, ref int pos, int end)
        {
            ulong v = 0;
            var shift = 0;
            while (true)
            {
                if (pos >= end || shift > 63)
                    throw new InvalidDataException("bad varint");
                var c = b[pos++];
                v |= (ulong)(c & 0x7f) << shift;
                shift += 7;
                if ((c & 0x80) == 0)
                    return v;
            }
        }

        public static string Hex(byte[] b, int off, int len)
        {
            var sb = new StringBuilder(len * 2);
            for (var i = 0; i < len; ++i)
                sb.Append(b[off + i].ToString("X2", CultureInfo.InvariantCulture));
            return sb.ToString();
        }

        private static bool IsPrintable(byte[] b, int off, int len)
        {
            for (var i = 0; i < len; ++i)
                if (b[off + i] < 0x20 || b[off + i] > 0x7e)
                    return false;
            return len > 0;
        }

        // Reads the varint and fixed32 fields of a message without a schema (used for the frame Header).
        public static Dictionary<int, ulong> ReadVarintFields(byte[] b, int start, int end)
        {
            var res = new Dictionary<int, ulong>();
            var pos = start;
            while (pos < end)
            {
                var tag = ReadVarint(b, ref pos, end);
                var num = (int)(tag >> 3);
                switch ((int)(tag & 7))
                {
                    case 0: res[num] = ReadVarint(b, ref pos, end); break;
                    case 1: pos += 8; break;
                    case 2: pos += (int)ReadVarint(b, ref pos, end); break;
                    case 5:
                        if (pos + 4 > end) throw new InvalidDataException("truncated fixed32");
                        res[num] = BitConverter.ToUInt32(b, pos);
                        pos += 4;
                        break;
                    default: throw new InvalidDataException("bad wire type");
                }
            }
            return res;
        }

        public static void Dump(StringBuilder sb, string messageName, byte[] b, int start, int end, int indent)
        {
            RpcMessage msg;
            BattlenetRpcSchema.Messages.TryGetValue(messageName ?? string.Empty, out msg);
            var pad = new string(' ', indent * 2);
            var pos = start;
            try
            {
                while (pos < end)
                {
                    var tag = ReadVarint(b, ref pos, end);
                    var num = (int)(tag >> 3);
                    var wt = (int)(tag & 7);
                    RpcField f = null;
                    if (msg != null)
                        msg.Fields.TryGetValue(num, out f);
                    var name = f != null ? f.Name : "[unknown " + num + "]";

                    switch (wt)
                    {
                        case 0:
                        {
                            var v = ReadVarint(b, ref pos, end);
                            sb.Append(pad).Append(name).Append(": ").Append(FormatScalar(f, v)).AppendLine();
                            break;
                        }
                        case 1:
                        {
                            if (pos + 8 > end) throw new InvalidDataException("truncated fixed64");
                            var v = BitConverter.ToUInt64(b, pos);
                            pos += 8;
                            sb.Append(pad).Append(name).Append(": ");
                            if (f != null && f.Type == 1)
                                sb.Append(BitConverter.Int64BitsToDouble((long)v).ToString("R", CultureInfo.InvariantCulture));
                            else
                                sb.Append("0x").Append(v.ToString("X16", CultureInfo.InvariantCulture));
                            sb.AppendLine();
                            break;
                        }
                        case 5:
                        {
                            if (pos + 4 > end) throw new InvalidDataException("truncated fixed32");
                            var v = BitConverter.ToUInt32(b, pos);
                            pos += 4;
                            sb.Append(pad).Append(name).Append(": ");
                            if (f != null && f.Type == 2)
                                sb.Append(BitConverter.ToSingle(b, pos - 4).ToString("R", CultureInfo.InvariantCulture));
                            else
                                sb.Append("0x").Append(v.ToString("X8", CultureInfo.InvariantCulture));
                            sb.AppendLine();
                            break;
                        }
                        case 2:
                        {
                            var len = (int)ReadVarint(b, ref pos, end);
                            if (len < 0 || pos + len > end) throw new InvalidDataException("truncated field " + num);
                            if (f != null && f.Type == 11)
                            {
                                sb.Append(pad).Append(name).Append(" (").Append(ShortName(f.TypeName)).Append("):").AppendLine();
                                Dump(sb, f.TypeName, b, pos, pos + len, indent + 1);
                            }
                            else if (f != null && f.Type == 9)
                            {
                                sb.Append(pad).Append(name).Append(": \"").Append(Encoding.UTF8.GetString(b, pos, len)).Append('"').AppendLine();
                            }
                            else if (f != null && f.Type == 12)
                            {
                                sb.Append(pad).Append(name).Append(" (").Append(len).Append("): ").Append(Hex(b, pos, len));
                                if (IsPrintable(b, pos, len))
                                    sb.Append("  \"").Append(Encoding.ASCII.GetString(b, pos, len)).Append('"');
                                sb.AppendLine();
                            }
                            else
                            {
                                sb.Append(pad).Append(name).Append(" (").Append(len).Append("): ").Append(Hex(b, pos, len)).AppendLine();
                            }
                            pos += len;
                            break;
                        }
                        default:
                            throw new InvalidDataException("unsupported wire type " + wt);
                    }
                }
            }
            catch (Exception ex)
            {
                sb.Append(pad).Append("<decode error: ").Append(ex.Message).Append(" at offset ").Append(pos - start).Append(">").AppendLine();
                if (pos < end)
                    sb.Append(pad).Append("rest: ").Append(Hex(b, pos, end - pos)).AppendLine();
            }
        }

        private static string FormatScalar(RpcField f, ulong v)
        {
            if (f == null)
                return v.ToString(CultureInfo.InvariantCulture);
            switch (f.Type)
            {
                case 8: return v != 0 ? "true" : "false";
                case 3: case 5: return ((long)v).ToString(CultureInfo.InvariantCulture);
                case 17: return ((int)((v >> 1) ^ (ulong)(-(long)(v & 1)))).ToString(CultureInfo.InvariantCulture);
                case 18: return ((long)((v >> 1) ^ (ulong)(-(long)(v & 1)))).ToString(CultureInfo.InvariantCulture);
                case 14:
                {
                    Dictionary<int, string> e;
                    string n;
                    if (BattlenetRpcSchema.Enums.TryGetValue(f.TypeName, out e) && e.TryGetValue((int)v, out n))
                        return n + " (" + (int)v + ")";
                    return ((int)v).ToString(CultureInfo.InvariantCulture);
                }
                default: return v.ToString(CultureInfo.InvariantCulture);
            }
        }
    }

    // Reader/dumper of the raw frame traces written by the server (bnetd config key Bnet.TraceFile, file magic "BNTRACE1").
    public static class BattlenetRpcTrace
    {
        private const string Magic = "BNTRACE1";

        public static bool IsTrace(string fileName)
        {
            try
            {
                using (var fs = File.OpenRead(fileName))
                {
                    var m = new byte[Magic.Length];
                    return fs.Read(m, 0, m.Length) == m.Length && Encoding.ASCII.GetString(m) == Magic;
                }
            }
            catch (IOException)
            {
                return false;
            }
        }

        private struct Pending
        {
            public uint ServiceHash;
            public uint MethodId;
        }

        // Header field numbers of bgs.protocol.Header (service_id 1, method_id 2, token 3, object_id 4, size 5, status 6, service_hash 11 as fixed32).
        public static string Dump(string fileName)
        {
            var data = File.ReadAllBytes(fileName);
            var sb = new StringBuilder();
            var pos = Magic.Length;
            var pending = new Dictionary<string, Pending>();
            var number = 0;
            ulong firstMs = 0;
            while (pos + 19 <= data.Length)
            {
                var dir = data[pos];
                var conn = BitConverter.ToUInt32(data, pos + 1);
                var ms = BitConverter.ToUInt64(data, pos + 5);
                var hl = BitConverter.ToUInt16(data, pos + 13);
                var pl = (int)BitConverter.ToUInt32(data, pos + 15);
                pos += 19;
                if (pos + hl + pl > data.Length)
                    break;
                var hdrPos = pos;
                var payPos = pos + hl;
                pos += hl + pl;
                if (number == 0)
                    firstMs = ms;

                Dictionary<int, ulong> h;
                try
                {
                    h = BattlenetRpcDecoder.ReadVarintFields(data, hdrPos, hdrPos + hl);
                }
                catch (InvalidDataException)
                {
                    sb.AppendFormat("# Frame {0}: unparsable header {1}", number++, BattlenetRpcDecoder.Hex(data, hdrPos, hl)).AppendLine();
                    continue;
                }

                ulong v;
                var serviceId = h.TryGetValue(1, out v) ? v : 0;
                var methodId = h.TryGetValue(2, out v) ? (uint)v : 0u;
                var token = h.TryGetValue(3, out v) ? (uint)v : 0u;
                var status = h.TryGetValue(6, out v) ? (uint)v : 0u;
                var serviceHash = h.TryGetValue(11, out v) ? (uint)v : 0u;
                var isResponse = serviceId == 0xFE;
                var otherDir = dir == 0 ? 1 : 0;
                var key = conn + ":" + (isResponse ? otherDir : dir) + ":" + token;
                if (isResponse)
                {
                    Pending p;
                    if (pending.TryGetValue(key, out p))
                    {
                        serviceHash = p.ServiceHash;
                        methodId = p.MethodId;
                        pending.Remove(key);
                    }
                    else
                        serviceHash = 0;
                }
                else
                    pending[key] = new Pending { ServiceHash = serviceHash, MethodId = methodId };

                RpcService svc;
                RpcMethod method = null;
                var svcName = serviceHash != 0 ? "0x" + serviceHash.ToString("X8") : "?";
                var methodName = isResponse && serviceHash == 0 ? "?" : methodId.ToString();
                if (BattlenetRpcSchema.Services.TryGetValue(serviceHash, out svc))
                {
                    svcName = svc.Name;
                    if (svc.Methods.TryGetValue(methodId, out method))
                        methodName = method.Name;
                }

                sb.AppendFormat("# Frame {0}: {1}.{2:000} conn {3} {4} {5} token {6}  {7}.{8}",
                    number++, (firstMs == 0 ? 0 : (ms - firstMs) / 1000), (ms - firstMs) % 1000, conn,
                    dir == 0 ? "C>S" : "S>C", isResponse ? "RESPONSE" : "REQUEST", token, svcName, methodName);
                if (!isResponse && h.TryGetValue(4, out v))
                    sb.AppendFormat(" object_id {0}", v);
                if (isResponse)
                    sb.AppendFormat(" status {0} ({1})", status, ((BattlenetRpcErrorCode)status));
                sb.AppendFormat(" payload {0} bytes", pl).AppendLine();

                if (pl > 0)
                {
                    var typeName = method != null ? (isResponse ? method.Output : method.Input) : null;
                    if (typeName == "bgs.protocol.NoData")
                        typeName = null;
                    if (typeName != null)
                        BattlenetRpcDecoder.Dump(sb, typeName, data, payPos, payPos + pl, 1);
                    else
                        sb.Append("  raw: ").Append(BattlenetRpcDecoder.Hex(data, payPos, pl)).AppendLine();
                }
            }

            return sb.ToString();
        }
    }
}
