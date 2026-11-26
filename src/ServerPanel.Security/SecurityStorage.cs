using System.Security.AccessControl;
using System.Security.Principal;

namespace ServerPanel.Security;

public static class SecurityStorage
{
    public static void PreparePrivateDirectory(string path)
    {
        var existed = Directory.Exists(path);
        var directory = Directory.CreateDirectory(path);
        if (OperatingSystem.IsWindows())
        {
            var owner = WindowsIdentity.GetCurrent().User ?? throw new UnauthorizedAccessException();
            var allowed = new[] { owner.Value, "S-1-5-18", "S-1-5-32-544" };
            if (!existed)
            {
                var security = new DirectorySecurity(); security.SetAccessRuleProtection(true, false);
                foreach (var id in allowed) security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(id), FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
                directory.SetAccessControl(security);
            }
            var rules = directory.GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier));
            foreach (FileSystemAccessRule rule in rules)
                if (rule.AccessControlType == AccessControlType.Allow && !allowed.Contains(rule.IdentityReference.Value) &&
                    !(rule.IdentityReference.Value == "S-1-3-0" && (rule.PropagationFlags & PropagationFlags.InheritOnly) != 0))
                    throw new UnauthorizedAccessException("Security directory and inherited child permissions must be private to this account, Administrators and SYSTEM.");
        }
        else
        {
            if (!existed) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            if ((File.GetUnixFileMode(path) & (UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
                UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute)) != 0)
                throw new UnauthorizedAccessException("Create a dedicated security directory with mode 0700.");
        }
    }
}
