using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

internal static class Program
{
    private const int TokenUser = 1;
    private const int TokenStatistics = 10;
    private const int TokenIntegrityLevel = 25;
    private const uint TokenQuery = 0x0008;

    private static async Task<int> Main(string[] args)
    {
        if (Environment.GetEnvironmentVariable("NATIVE_ARGUMENT_PROBE_READY") is { } readyName)
        {
            try
            {
                using var ready = EventWaitHandle.OpenExisting(readyName);
                return ready.Set() ? 0 : 1;
            }
            catch (UnauthorizedAccessException error)
            {
                Console.Error.WriteLine($"{readyName}: {error}");
                return 1;
            }
        }

        var releaseName = Environment.GetEnvironmentVariable("NATIVE_ARGUMENT_PROBE_RELEASE");
        EventWaitHandle? openedRelease = null;
        if (releaseName is not null)
        {
            try { openedRelease = EventWaitHandle.OpenExisting(releaseName); }
            catch (UnauthorizedAccessException error)
            {
                Console.Error.WriteLine(ReleaseOpenDeniedFacts(releaseName, error));
                return 1;
            }
        }
        using var release = openedRelease;
        var consolePids = new uint[256];
        var count = GetConsoleProcessList(consolePids, (uint)consolePids.Length);
        if (count > consolePids.Length)
        {
            consolePids = new uint[count];
            count = GetConsoleProcessList(consolePids, (uint)consolePids.Length);
        }
        if (count > consolePids.Length)
            throw new InvalidOperationException("Probe console membership exceeded its buffer.");
        File.WriteAllText(Required("RECORD"), JsonSerializer.Serialize(new
        {
            Args = args,
            WorkingDirectory = Environment.CurrentDirectory,
            Pid = Environment.ProcessId,
            ConsolePids = consolePids.Take((int)count).ToArray()
        }));

        using var stdout = Console.OpenStandardOutput();
        using var stderr = Console.OpenStandardError();
        await Task.WhenAll(WriteBytes(stdout, "STDOUT"), WriteBytes(stderr, "STDERR"));
        if (release is not null && !release.WaitOne(TimeSpan.FromSeconds(60)))
            throw new TimeoutException("Probe release event was never signaled.");
        await Task.WhenAll(WriteBytes(stdout, "STDOUT_TAIL"), WriteBytes(stderr, "STDERR_TAIL"));
        return int.Parse(Required("EXIT_CODE"), CultureInfo.InvariantCulture);
    }

    private static string ReleaseOpenDeniedFacts(string name, UnauthorizedAccessException error) =>
        "native_argument_probe_release_open_denied " +
        Field("integrity", () => ReadTokenField(TokenIntegrityLevel, ReadSid)) + " " +
        Field("user", () => ReadTokenField(TokenUser, ReadSid)) + " " +
        // TOKEN_STATISTICS starts with TokenId followed by AuthenticationId, both LUIDs.
        Field("logonSession", () => ReadTokenField(TokenStatistics, data => $"0x{Marshal.ReadInt64(data, sizeof(long)):X16}")) + " " +
        Field("executable", () => Environment.ProcessPath
            ?? throw new InvalidOperationException("The probe executable path is unavailable.")) + " " +
        Field("event", () => name) + " " +
        Field("exception", error.ToString);

    private static string Field(string name, Func<string> read)
    {
        string value;
        try { value = read(); }
        catch (Exception error) { value = $"unavailable({error.GetType().Name}: {error.Message})"; }
        return $"{name}={JsonSerializer.Serialize(value)}";
    }

    private static string ReadSid(IntPtr data)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        return new SecurityIdentifier(Marshal.ReadIntPtr(data)).Value;
    }

    private static string ReadTokenField(int informationClass, Func<IntPtr, string> read)
    {
        if (!OpenProcessToken(GetCurrentProcess(), TokenQuery, out var token))
            throw new Win32Exception(Marshal.GetLastWin32Error());

        using (token)
        {
            GetTokenInformation(token, informationClass, IntPtr.Zero, 0, out var length);
            if (length == 0) throw new Win32Exception(Marshal.GetLastWin32Error());

            var data = Marshal.AllocHGlobal(length);
            try
            {
                if (!GetTokenInformation(token, informationClass, data, length, out _))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                return read(data);
            }
            finally { Marshal.FreeHGlobal(data); }
        }
    }

    private static string Required(string suffix) =>
        Environment.GetEnvironmentVariable("NATIVE_ARGUMENT_PROBE_" + suffix)
        ?? throw new InvalidOperationException("Missing probe setting: " + suffix);

    private static async Task WriteBytes(Stream stream, string suffix)
    {
        await stream.WriteAsync(Convert.FromBase64String(Required(suffix)));
        await stream.FlushAsync();
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetConsoleProcessList([Out] uint[] processList, uint processCount);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out SafeAccessTokenHandle token);

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int informationClass,
        IntPtr data, int length, out int returnedLength);
}
