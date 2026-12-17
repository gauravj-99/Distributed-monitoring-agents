using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Options;
using System.Runtime.Versioning;

namespace Websitestatus.Services;

public sealed class AgentCredentialStore(IOptions<AgentRegistrationOptions> options) : IAgentCredentialStore
{
    private readonly AgentRegistrationOptions _options = options.Value;

    /// <inheritdoc />
    public async Task<AgentLocalState?> LoadAsync(CancellationToken cancellationToken)
    {
        string path = _options.GetCredentialPath();
        if (!File.Exists(path))
        {
            return null;
        }

        if (OperatingSystem.IsLinux())
        {
            EnsurePrivateLinuxFile(path);
        }

        byte[] stored = await File.ReadAllBytesAsync(path, cancellationToken);
        byte[] plaintext = OperatingSystem.IsWindows() ? UnprotectForWindows(stored) : stored;
        try
        {
            AgentLocalState state = JsonSerializer.Deserialize<AgentLocalState>(plaintext)
                ?? throw new InvalidDataException("The saved agent registration state is invalid.");
            if (string.IsNullOrWhiteSpace(state.AgentCredential) || state.Configuration is null)
            {
                throw new InvalidDataException("The saved agent registration state is incomplete.");
            }

            return state;
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("The saved agent registration state is invalid.", exception);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(stored);
            if (!ReferenceEquals(stored, plaintext))
            {
                CryptographicOperations.ZeroMemory(plaintext);
            }
        }
    }

    /// <inheritdoc />
    public async Task SaveAsync(AgentLocalState state, CancellationToken cancellationToken)
    {
        string path = _options.GetCredentialPath();
        string? directory = Path.GetDirectoryName(path);
        if (string.IsNullOrWhiteSpace(directory))
        {
            throw new InvalidOperationException("The agent credential file path must have a parent directory.");
        }

        Directory.CreateDirectory(directory);
        byte[] plaintext = JsonSerializer.SerializeToUtf8Bytes(state);
        byte[] stored = OperatingSystem.IsWindows() ? ProtectForWindows(plaintext) : plaintext;
        string temporaryPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            var fileOptions = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None
            };
            if (OperatingSystem.IsLinux())
            {
                fileOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }

            await using (var stream = new FileStream(temporaryPath, fileOptions))
            {
                await stream.WriteAsync(stored, cancellationToken);
                await stream.FlushAsync(cancellationToken);
            }

            File.Move(temporaryPath, path, overwrite: true);
            if (OperatingSystem.IsLinux())
            {
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
            if (!ReferenceEquals(plaintext, stored))
            {
                CryptographicOperations.ZeroMemory(stored);
            }

            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }
    }

    /// <inheritdoc />
    public void DeleteEnrollmentToken()
    {
        string path = _options.GetEnrollmentTokenPath();
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }

    internal static string GetDefaultCredentialPath()
    {
        if (OperatingSystem.IsWindows())
        {
            Environment.SpecialFolder folder = Environment.UserInteractive
                ? Environment.SpecialFolder.LocalApplicationData
                : Environment.SpecialFolder.CommonApplicationData;
            return Path.Combine(Environment.GetFolderPath(folder), "Monitoring.Agent", "agent-state.bin");
        }

        return OperatingSystem.IsLinux() && Environment.UserInteractive
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".local", "state", "monitoring-agent", "agent-state.bin")
            : "/var/lib/monitoring-agent/agent-state.bin";
    }

    internal static string GetDefaultEnrollmentTokenPath()
    {
        if (OperatingSystem.IsWindows())
        {
            Environment.SpecialFolder folder = Environment.UserInteractive
                ? Environment.SpecialFolder.LocalApplicationData
                : Environment.SpecialFolder.CommonApplicationData;
            return Path.Combine(Environment.GetFolderPath(folder), "Monitoring.Agent", "enrollment-token");
        }

        return OperatingSystem.IsLinux() && Environment.UserInteractive
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".config", "monitoring-agent", "enrollment-token")
            : "/etc/monitoring-agent/enrollment-token";
    }

    [SupportedOSPlatform("linux")]
    internal static void EnsurePrivateLinuxFile(string path)
    {
        UnixFileMode mode = File.GetUnixFileMode(path);
        const UnixFileMode groupAndOtherAccess =
            UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
            UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;
        if ((mode & groupAndOtherAccess) != 0)
        {
            throw new UnauthorizedAccessException("The agent credential file must be accessible only to its owner.");
        }
    }

    [SupportedOSPlatform("windows")]
    private static byte[] ProtectForWindows(byte[] plaintext) => WindowsDataProtection.Transform(plaintext, protect: true);

    [SupportedOSPlatform("windows")]
    private static byte[] UnprotectForWindows(byte[] protectedData) =>
        WindowsDataProtection.Transform(protectedData, protect: false);

    private static class WindowsDataProtection
    {
        [SupportedOSPlatform("windows")]
        public static byte[] Transform(byte[] input, bool protect)
        {
            IntPtr inputBuffer = Marshal.AllocHGlobal(input.Length);
            Marshal.Copy(input, 0, inputBuffer, input.Length);
            var inputBlob = new DataBlob { Size = input.Length, Data = inputBuffer };
            try
            {
                bool succeeded = protect
                    ? CryptProtectData(ref inputBlob, null, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, out DataBlob outputBlob)
                    : CryptUnprotectData(ref inputBlob, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, out outputBlob);
                if (!succeeded)
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "Unable to protect the agent credential state.");
                }

                try
                {
                    byte[] output = new byte[outputBlob.Size];
                    Marshal.Copy(outputBlob.Data, output, 0, output.Length);
                    return output;
                }
                finally
                {
                    LocalFree(outputBlob.Data);
                }
            }
            finally
            {
                Marshal.FreeHGlobal(inputBuffer);
            }
        }

        [DllImport("Crypt32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CryptProtectData(
            ref DataBlob input, string? description, IntPtr optionalEntropy, IntPtr reserved,
            IntPtr prompt, uint flags, out DataBlob output);

        [DllImport("Crypt32.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CryptUnprotectData(
            ref DataBlob input, IntPtr description, IntPtr optionalEntropy, IntPtr reserved,
            IntPtr prompt, uint flags, out DataBlob output);

        [DllImport("Kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr memory);

        [StructLayout(LayoutKind.Sequential)]
        private struct DataBlob
        {
            public int Size;
            public IntPtr Data;
        }
    }
}
