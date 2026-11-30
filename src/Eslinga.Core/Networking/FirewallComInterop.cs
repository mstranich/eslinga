using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace Eslinga.Core.Networking;

[StructLayout(LayoutKind.Sequential)]
internal struct ComVariant
{
    public ushort Vt;
    public ushort Reserved1;
    public ushort Reserved2;
    public ushort Reserved3;
    public nint Data1;
    public nint Data2;
}

[GeneratedComInterface]
[Guid("00020400-0000-0000-C000-000000000046")]
internal partial interface IDispatchStub
{
    [PreserveSig]
    int GetTypeInfoCount(out uint pctinfo);

    [PreserveSig]
    int GetTypeInfo(uint iTInfo, uint lcid, out nint ppTInfo);

    [PreserveSig]
    int GetIDsOfNames(in Guid riid, nint rgszNames, uint cNames, uint lcid, nint rgDispId);

    [PreserveSig]
    int Invoke(int dispIdMember, in Guid riid, uint lcid, ushort wFlags, nint pDispParams, nint pVarResult, nint pExcepInfo, nint puArgErr);
}

[GeneratedComInterface]
[Guid("00020404-0000-0000-C000-000000000046")]
internal partial interface IEnumVariant
{
    [PreserveSig]
    int Next(uint celt, ref ComVariant rgVar, out uint pCeltFetched);

    [PreserveSig]
    int Skip(uint celt);

    [PreserveSig]
    int Reset();

    [PreserveSig]
    int Clone(out nint ppEnum);
}

[GeneratedComInterface(StringMarshalling = StringMarshalling.Custom, StringMarshallingCustomType = typeof(BStrStringMarshaller))]
[Guid("AF230D27-BABA-4E42-ACED-F524F22CFCE2")]
internal partial interface INetFwRule : IDispatchStub
{
    string GetName();
    void SetName(string value);

    string GetDescription();
    void SetDescription(string value);

    string GetApplicationName();
    void SetApplicationName(string value);

    string GetServiceName();
    void SetServiceName(string value);

    int GetProtocol();
    void SetProtocol(int value);

    string GetLocalPorts();
    void SetLocalPorts(string value);

    string GetRemotePorts();
    void SetRemotePorts(string value);

    string GetLocalAddresses();
    void SetLocalAddresses(string value);

    string GetRemoteAddresses();
    void SetRemoteAddresses(string value);

    string GetIcmpTypesAndCodes();
    void SetIcmpTypesAndCodes(string value);

    int GetDirection();
    void SetDirection(int value);

    ComVariant GetInterfaces();
    void SetInterfaces(ComVariant value);

    string GetInterfaceTypes();
    void SetInterfaceTypes(string value);

    short GetEnabled();
    void SetEnabled(short value);

    string GetGrouping();
    void SetGrouping(string value);

    int GetProfiles();
    void SetProfiles(int value);

    short GetEdgeTraversal();
    void SetEdgeTraversal(short value);

    int GetAction();
    void SetAction(int value);
}

[GeneratedComInterface(StringMarshalling = StringMarshalling.Custom, StringMarshallingCustomType = typeof(BStrStringMarshaller))]
[Guid("9C4C6277-5027-441E-AFAE-CA1F542DA009")]
internal partial interface INetFwRules : IDispatchStub
{
    int GetCount();
    void Add(INetFwRule rule);
    void Remove(string name);

    [PreserveSig]
    int Item(string name, out INetFwRule? rule);

    nint GetNewEnum();
}

[GeneratedComInterface(StringMarshalling = StringMarshalling.Custom, StringMarshallingCustomType = typeof(BStrStringMarshaller))]
[Guid("98325047-C671-4174-8D81-DEFCD3F03186")]
internal partial interface INetFwPolicy2 : IDispatchStub
{
    int GetCurrentProfileTypes();
    short GetFirewallEnabled(int profileType);
    void SetFirewallEnabled(int profileType, short enabled);
    ComVariant GetExcludedInterfaces(int profileType);
    void SetExcludedInterfaces(int profileType, ComVariant interfaces);
    short GetBlockAllInboundTraffic(int profileType);
    void SetBlockAllInboundTraffic(int profileType, short block);
    short GetNotificationsDisabled(int profileType);
    void SetNotificationsDisabled(int profileType, short disabled);
    short GetUnicastResponsesToMulticastBroadcastDisabled(int profileType);
    void SetUnicastResponsesToMulticastBroadcastDisabled(int profileType, short disabled);
    INetFwRules GetRules();
}

internal static partial class FirewallComInterop
{
    internal static readonly Guid ClsidNetFwPolicy2 = new("E2B3C97F-6AE1-41AC-817A-F6F92166D7DD");
    internal static readonly Guid ClsidNetFwRule = new("2C5BC43E-3369-4C33-AB0C-BE9469677AF4");
    internal static readonly Guid IidINetFwPolicy2 = new("98325047-C671-4174-8D81-DEFCD3F03186");
    internal static readonly Guid IidINetFwRule = new("AF230D27-BABA-4E42-ACED-F524F22CFCE2");
    internal static readonly Guid IidIEnumVariant = new("00020404-0000-0000-C000-000000000046");

    internal const uint ClsctxInprocServer = 0x1;
    internal const uint CoinitMultithreaded = 0x0;
    internal const int SOk = 0;
    internal const int SFalse = 1;
    internal const int RpcEChangedMode = unchecked((int)0x80010106);
    internal const int ErrorFileNotFoundHr = unchecked((int)0x80070002);
    internal const ushort VtDispatch = 9;
    internal const ushort VtUnknown = 13;

    internal const int NetFwRuleDirectionIn = 1;
    internal const int NetFwActionAllow = 1;
    internal const short VariantTrue = -1;
    internal const short VariantFalse = 0;

    internal static readonly StrategyBasedComWrappers Wrappers = new();

    [LibraryImport("ole32.dll")]
    internal static partial int CoInitializeEx(nint pvReserved, uint dwCoInit);

    [LibraryImport("ole32.dll")]
    internal static partial void CoUninitialize();

    [LibraryImport("ole32.dll")]
    internal static partial int CoCreateInstance(
        in Guid rclsid,
        nint pUnkOuter,
        uint dwClsContext,
        in Guid riid,
        out nint ppv);

    [LibraryImport("oleaut32.dll")]
    internal static partial int VariantClear(ref ComVariant pvarg);

    internal static ComApartmentScope EnterComApartment() => new();

    internal static INetFwPolicy2 CreatePolicy2()
    {
        int hr = CoCreateInstance(in ClsidNetFwPolicy2, nint.Zero, ClsctxInprocServer, in IidINetFwPolicy2, out nint ptr);
        Marshal.ThrowExceptionForHR(hr);

        try
        {
            return (INetFwPolicy2)Wrappers.GetOrCreateObjectForComInstance(ptr, CreateObjectFlags.UniqueInstance);
        }
        finally
        {
            Marshal.Release(ptr);
        }
    }

    internal static INetFwRule CreateRule()
    {
        int hr = CoCreateInstance(in ClsidNetFwRule, nint.Zero, ClsctxInprocServer, in IidINetFwRule, out nint ptr);
        Marshal.ThrowExceptionForHR(hr);

        try
        {
            return (INetFwRule)Wrappers.GetOrCreateObjectForComInstance(ptr, CreateObjectFlags.UniqueInstance);
        }
        finally
        {
            Marshal.Release(ptr);
        }
    }

    internal static IEnumVariant QueryEnumVariant(nint unknownPtr)
    {
        int hr = Marshal.QueryInterface(unknownPtr, in IidIEnumVariant, out nint enumPtr);
        Marshal.ThrowExceptionForHR(hr);

        try
        {
            return (IEnumVariant)Wrappers.GetOrCreateObjectForComInstance(enumPtr, CreateObjectFlags.UniqueInstance);
        }
        finally
        {
            Marshal.Release(enumPtr);
        }
    }

    internal static INetFwRule? TryQueryRuleFromVariant(in ComVariant variant)
    {
        if (variant.Vt is not (VtDispatch or VtUnknown) || variant.Data1 == nint.Zero)
        {
            return null;
        }

        int hr = Marshal.QueryInterface(variant.Data1, in IidINetFwRule, out nint rulePtr);
        Marshal.ThrowExceptionForHR(hr);

        try
        {
            return (INetFwRule)Wrappers.GetOrCreateObjectForComInstance(rulePtr, CreateObjectFlags.UniqueInstance);
        }
        finally
        {
            Marshal.Release(rulePtr);
        }
    }

    internal readonly struct ComApartmentScope : IDisposable
    {
        private readonly bool _shouldUninitialize;

        public ComApartmentScope()
        {
            int hr = CoInitializeEx(nint.Zero, CoinitMultithreaded);
            if (hr is SOk or SFalse)
            {
                _shouldUninitialize = true;
            }
            else if (hr == RpcEChangedMode)
            {
                _shouldUninitialize = false;
            }
            else
            {
                Marshal.ThrowExceptionForHR(hr);
                _shouldUninitialize = false;
            }
        }

        public void Dispose()
        {
            if (_shouldUninitialize)
            {
                CoUninitialize();
            }
        }
    }
}
