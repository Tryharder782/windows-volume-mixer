using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;

namespace VolumeMixer.Services;

internal static class PolicyConfigClient
{
    private static readonly Guid PolicyConfigClientId = new("870af99c-171d-4f9e-af0d-e63df40c2bc9");

    private static readonly Role[] AllRoles =
    [
        Role.Console,
        Role.Multimedia,
        Role.Communications
    ];

    public static bool SetDefaultForAllRoles(string endpointId)
    {
        if (string.IsNullOrWhiteSpace(endpointId)) return false;

        try
        {
            var type = Type.GetTypeFromCLSID(PolicyConfigClientId, throwOnError: true)!;
            var obj = Activator.CreateInstance(type);
            if (obj is IPolicyConfig policyConfig)
            {
                bool ok = true;
                foreach (var role in AllRoles)
                {
                    if (policyConfig.SetDefaultEndpoint(endpointId, role) != 0)
                        ok = false;
                }
                return ok;
            }

            if (obj is IPolicyConfigVista vista)
            {
                bool ok = true;
                foreach (var role in AllRoles)
                {
                    if (vista.SetDefaultEndpoint(endpointId, role) != 0)
                        ok = false;
                }
                return ok;
            }
        }
        catch
        {
            return false;
        }

        return false;
    }

    [ComImport]
    [Guid("f8679f50-850a-41cf-9c72-430f290290c8")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPolicyConfig
    {
        void GetMixFormat();
        void GetDeviceFormat();
        void ResetDeviceFormat();
        void SetDeviceFormat();
        void GetProcessingPeriod();
        void SetProcessingPeriod();
        void GetShareMode();
        void SetShareMode();
        void GetPropertyValue();
        void SetPropertyValue();
        [PreserveSig]
        int SetDefaultEndpoint(
            [MarshalAs(UnmanagedType.LPWStr)] string wszDeviceId,
            Role role);
        void SetEndpointVisibility();
    }

    [ComImport]
    [Guid("568b9108-44bf-40b4-9006-86afe5b5a620")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPolicyConfigVista
    {
        void GetMixFormat();
        void GetDeviceFormat();
        void ResetDeviceFormat();
        void SetDeviceFormat();
        void GetProcessingPeriod();
        void SetProcessingPeriod();
        void GetShareMode();
        void SetShareMode();
        void GetPropertyValue();
        void SetPropertyValue();
        [PreserveSig]
        int SetDefaultEndpoint(
            [MarshalAs(UnmanagedType.LPWStr)] string wszDeviceId,
            Role role);
    }
}
