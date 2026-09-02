using NAudio.CoreAudioApi;
using System;
using System.Runtime.InteropServices;

namespace MuteMaster.Core
{
    /// <summary>
    /// Changes which endpoint Windows treats as the default.
    ///
    /// Windows exposes no supported API for this. Every tool that offers it
    /// (SoundSwitch, AudioSwitcher and friends) drives the undocumented
    /// IPolicyConfig COM interface, so this is well-trodden but unsupported:
    /// treat failure as an expected outcome and always verify the result
    /// rather than trusting the HRESULT.
    /// </summary>
    public static class DefaultDeviceSwitcher
    {
        [ComImport, Guid("870af99c-171d-4f9e-af0d-e63df40c2bc9")]
        private class PolicyConfigClient { }

        [ComImport, Guid("f8679f50-850a-41cf-9c72-430f290290c8"),
         InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IPolicyConfig
        {
            // Only SetDefaultEndpoint is ever called, but every method ahead of
            // it must be declared so its vtable slot lands in the right place.
            [PreserveSig] int GetMixFormat(IntPtr a, IntPtr b);
            [PreserveSig] int GetDeviceFormat(IntPtr a, int b, IntPtr c);
            [PreserveSig] int ResetDeviceFormat(IntPtr a);
            [PreserveSig] int SetDeviceFormat(IntPtr a, IntPtr b, IntPtr c);
            [PreserveSig] int GetProcessingPeriod(IntPtr a, int b, IntPtr c, IntPtr d);
            [PreserveSig] int SetProcessingPeriod(IntPtr a, IntPtr b);
            [PreserveSig] int GetShareMode(IntPtr a, IntPtr b);
            [PreserveSig] int SetShareMode(IntPtr a, IntPtr b);
            [PreserveSig] int GetPropertyValue(IntPtr a, int b, IntPtr c, IntPtr d);
            [PreserveSig] int SetPropertyValue(IntPtr a, int b, IntPtr c, IntPtr d);
            [PreserveSig] int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string deviceId, int role);
            [PreserveSig] int SetEndpointVisibility(IntPtr a, int b);
        }

        // eConsole, eMultimedia, eCommunications
        private static readonly int[] AllRoles = { 0, 1, 2 };

        /// <summary>
        /// Makes <paramref name="deviceId"/> the default for every role.
        /// Returns false — without throwing — if the switch did not take.
        /// </summary>
        public static bool TrySetDefault(string deviceId, bool input)
        {
            if (string.IsNullOrEmpty(deviceId)) return false;

            object? client = null;
            try
            {
                client = new PolicyConfigClient();
                if (client is not IPolicyConfig config) return false;

                // Windows keeps the three roles independently. Setting only one
                // leaves applications split across two different devices.
                foreach (int role in AllRoles)
                {
                    if (config.SetDefaultEndpoint(deviceId, role) != 0) return false;
                }
            }
            catch
            {
                return false;
            }
            finally
            {
                if (client != null)
                {
                    try { Marshal.ReleaseComObject(client); } catch { }
                }
            }

            return IsDefault(deviceId, input);
        }

        /// <summary>Reads back what Windows actually settled on.</summary>
        private static bool IsDefault(string deviceId, bool input)
        {
            var flow = input ? DataFlow.Capture : DataFlow.Render;
            try
            {
                using var enumerator = new MMDeviceEnumerator();
                foreach (var role in new[] { Role.Console, Role.Multimedia, Role.Communications })
                {
                    using var device = enumerator.GetDefaultAudioEndpoint(flow, role);
                    if (device == null ||
                        !string.Equals(device.ID, deviceId, StringComparison.OrdinalIgnoreCase))
                        return false;
                }
                return true;
            }
            catch { return false; }
        }
    }
}
