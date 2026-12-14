using System.Buffers.Binary;
using System.ComponentModel;
using System.Net;
using System.Net.Sockets;
using System.Security.AccessControl;
using System.Security.Principal;
using Windows.Win32;
using Windows.Win32.NetworkManagement.WindowsFilteringPlatform;
using static Windows.Win32.NetworkManagement.WindowsFilteringPlatform.FWP_ACTION_TYPE;
using static Windows.Win32.NetworkManagement.WindowsFilteringPlatform.FWP_DATA_TYPE;

namespace Classroom.WebFirewall;

// Dynamic WFP objects disappear if the service stops. Exceptions are soft permits
// in our own sublayer, so other Windows and school policies still apply.
internal sealed unsafe class WfpBrowserFilter : IDisposable
{
    internal const string Name = "SLC LabLink Web Filter";
    private readonly Guid layerId = Guid.NewGuid();
    private static readonly ushort[] WebPorts = [80, 443, 8080, 8443];
    private FWPM_ENGINE_HANDLE engine;
    private List<ulong> installed = [];

    internal void Replace(SecurityIdentifier user, string[] programs, bool allowOnly, IPAddress[] addresses)
    {
        if (programs.Length == 0) throw new InvalidOperationException("No supported browsers installed");
        if (engine.IsNull) Open();
        Check(PInvoke.FwpmTransactionBegin0(engine, 0));
        try
        {
            var next = new List<ulong>();
            foreach (var id in installed) Check(PInvoke.FwpmFilterDeleteById0(engine, id));
            var descriptor = new RawSecurityDescriptor($"D:(A;;0x1;;;{user.Value})");
            var bytes = new byte[descriptor.BinaryLength];
            descriptor.GetBinaryForm(bytes, 0);
            fixed (byte* data = bytes)
            {
                var account = new FWP_BYTE_BLOB { data = data, size = (uint)bytes.Length };
                foreach (var program in programs)
                {
                    FWP_BYTE_BLOB* app = null;
                    fixed (char* path = program) Check(PInvoke.FwpmGetAppIdFromFileName0(path, &app));
                    try
                    {
                        foreach (var address in addresses)
                            next.Add(Add(app, &account, address.AddressFamily, address, 0, allowOnly));
                        if (!allowOnly) continue;
                        foreach (var port in WebPorts)
                        {
                            next.Add(Add(app, &account, AddressFamily.InterNetwork, null, port, false));
                            next.Add(Add(app, &account, AddressFamily.InterNetworkV6, null, port, false));
                        }
                    }
                    finally { PInvoke.FwpmFreeMemory0((void**)&app); }
                }
            }
            Check(PInvoke.FwpmTransactionCommit0(engine));
            installed = next;
        }
        catch
        {
            PInvoke.FwpmTransactionAbort0(engine);
            throw;
        }
    }

    private void Open()
    {
        fixed (char* name = Name)
        {
            var session = new FWPM_SESSION0 { flags = PInvoke.FWPM_SESSION_FLAG_DYNAMIC, txnWaitTimeoutInMSec = 2000 };
            session.displayData.name = name;
            FWPM_ENGINE_HANDLE handle;
            Check(PInvoke.FwpmEngineOpen0(default, PInvoke.RPC_C_AUTHN_WINNT, null, &session, &handle));
            var layer = new FWPM_SUBLAYER0 { subLayerKey = layerId, weight = 100 };
            layer.displayData.name = name;
            var status = PInvoke.FwpmSubLayerAdd0(handle, &layer, default);
            if (status != 0) PInvoke.FwpmEngineClose0(handle);
            Check(status);
            engine = handle;
        }
    }

    private ulong Add(FWP_BYTE_BLOB* app, FWP_BYTE_BLOB* account, AddressFamily family,
        IPAddress? address, ushort port, bool permit)
    {
        var conditions = stackalloc FWPM_FILTER_CONDITION0[3];
        conditions[0] = new() { fieldKey = PInvoke.FWPM_CONDITION_ALE_APP_ID };
        conditions[0].conditionValue.type = FWP_BYTE_BLOB_TYPE;
        conditions[0].conditionValue.byteBlob = app;
        conditions[1] = new() { fieldKey = PInvoke.FWPM_CONDITION_ALE_USER_ID };
        conditions[1].conditionValue.type = FWP_SECURITY_DESCRIPTOR_TYPE;
        conditions[1].conditionValue.sd = account;
        var ipv4 = family == AddressFamily.InterNetwork;
        FWP_BYTE_ARRAY16 v6 = default;
        if (address is null)
        {
            conditions[2] = new() { fieldKey = PInvoke.FWPM_CONDITION_IP_REMOTE_PORT };
            conditions[2].conditionValue.type = FWP_UINT16;
            conditions[2].conditionValue.uint16 = port;
        }
        else
        {
            conditions[2] = new() { fieldKey = PInvoke.FWPM_CONDITION_IP_REMOTE_ADDRESS };
            if (ipv4)
            {
                conditions[2].conditionValue.type = FWP_UINT32;
                conditions[2].conditionValue.uint32 = BinaryPrimitives.ReadUInt32BigEndian(address.GetAddressBytes());
            }
            else
            {
                address.TryWriteBytes(new Span<byte>(&v6, 16), out _);
                conditions[2].conditionValue.type = FWP_BYTE_ARRAY16_TYPE;
                conditions[2].conditionValue.byteArray16 = &v6;
            }
        }
        var filter = new FWPM_FILTER0
        {
            layerKey = ipv4 ? PInvoke.FWPM_LAYER_ALE_AUTH_CONNECT_V4 : PInvoke.FWPM_LAYER_ALE_AUTH_CONNECT_V6,
            subLayerKey = layerId, filterCondition = conditions, numFilterConditions = 3
        };
        filter.weight.type = FWP_UINT8;
        filter.weight.uint8 = permit ? (byte)14 : (byte)1;
        filter.action.type = permit ? FWP_ACTION_PERMIT : FWP_ACTION_BLOCK;
        ulong id;
        fixed (char* name = Name)
        {
            filter.displayData.name = name;
            Check(PInvoke.FwpmFilterAdd0(engine, &filter, default, &id));
        }
        return id;
    }

    private static void Check(uint status)
    {
        if (status != 0) throw new Win32Exception(unchecked((int)status));
    }

    public void Dispose()
    {
        if (!engine.IsNull) PInvoke.FwpmEngineClose0(engine);
        engine = default;
        installed.Clear();
    }
}
