// il2native: the host's name for IPGlobalProperties.HostName and DomainName (upstream's System.Native calls), over the host's `host_name` import
// (Node's os.hostname()); the host has no domain name.
using Il2Native.Runtime;

internal static partial class Interop
{
    internal static partial class Sys
    {
        [Import("il2native", "host_name")] private static unsafe extern int HostNameImport(byte* buffer, int size);

        private static unsafe partial int GetHostName(byte* name, int nameLength)
        {
            int n = HostNameImport(null, 0);
            if (n < 0 || n >= nameLength) return -1;
            HostNameImport(name, nameLength);
            name[n] = 0;
            return 0;
        }

        private static unsafe partial int GetDomainName(byte* name, int nameLength)
        {
            if (nameLength < 1) return -1;
            name[0] = 0;
            return 0;
        }
    }
}
