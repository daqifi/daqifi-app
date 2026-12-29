using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.InteropServices;
using System.IO;
using Daqifi.Core.Device.Discovery;
using Daqifi.Desktop.Common;
using Daqifi.Desktop.Helpers;
using Daqifi.Desktop.Services;
using Daqifi.Desktop.Common.Loggers;

namespace Daqifi.Desktop.Configuration;

public static class FirewallConfiguration
{
    private static readonly IAppLogger Logger = AppLogger.Instance;

    // Not upstream's "DAQiFi Desktop": that is the WPF app's rule, and sharing its name would make
    // a by-name cleanup (netsh, an IT script) take both apps' rules at once (#353).
    private const string RuleName = "DAQiFi";

    private static readonly WindowsFirewallWrapper FirewallHelper = new();
    private static readonly IMessageBoxService MessageBox = new AvaloniaMessageBoxService();

    public static void InitializeFirewallRules()
    {
        try
        {
            // The single source of truth for "is this process elevated" (AppDataPaths.IsElevated).
            // The one caller already gates on the same value, so this
            // is a precondition re-check, not a second opinion — there used to be a second
            // implementation here (WindowsPrincipalAdminChecker) with byte-identical logic.
            if (!AppDataPaths.IsElevated)
            {
                // Avalonia message boxes are async-only; the informational prompt's result was
                // unused upstream, so fire-and-forget keeps this path synchronous.
                _ = MessageBox.ShowAsync(
                    "DAQiFi Desktop requires firewall permissions to discover devices on your network. " +
                    "Please run the application as administrator to automatically configure firewall rules, " +
                    "or manually add firewall rules for both private and public networks.",
                    "Firewall Configuration Required",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }

            var appPath = Process.GetCurrentProcess().MainModule?.FileName;

            // Validate application path
            if (!IsValidApplicationPath(appPath))
            {
                throw new InvalidOperationException("Invalid or missing application path for firewall rule creation.");
            }

            // Name AND executable (#353): see FirewallRuleMatch for why the name alone missed
            // this copy, and why no other rule counts.
            if (FirewallHelper.RuleExists(RuleName, appPath))
            {
                return;
            }

            FirewallHelper.CreateUdpRule(RuleName, appPath, WifiDeviceFinder.DefaultDiscoveryPort);
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Failed to initialize firewall rules for DAQiFi Desktop");
            _ = MessageBox.ShowAsync(
                FailureText.WithDetails(
                    "The app could not add its rule to the Windows firewall, so it can fail to find devices over WiFi. " +
                    "To allow the app, open Windows Security, Firewall & network protection, Allow an app through " +
                    "firewall, and select private and public networks. A device connected by USB needs no rule.",
                    ex.Message),
                "Firewall Configuration Error",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    private static bool IsValidApplicationPath([NotNullWhen(true)] string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        try
        {
            // Check if file exists and has .exe extension
            return File.Exists(path) && Path.GetExtension(path).Equals(".exe", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }
}

public class WindowsFirewallWrapper
{
    private static readonly IAppLogger Logger = AppLogger.Instance;

    private static object GetPolicy() =>
        CreateComObject("HNetCfg.FwPolicy2", "Windows Firewall COM interface not available on this system");

    // COM is Windows-only (CA1416). Off Windows, Type.GetTypeFromProgID answers null and nothing is
    // a COM object, so the OperatingSystem.IsWindows() checks in these two helpers change no outcome.
    private static object CreateComObject(string progId, string unavailableMessage)
    {
        var type = (OperatingSystem.IsWindows() ? Type.GetTypeFromProgID(progId) : null)
                   ?? throw new InvalidOperationException(unavailableMessage);
        return Activator.CreateInstance(type)!;
    }

    private static void Release(object? comObject)
    {
        if (comObject is not null && OperatingSystem.IsWindows() && Marshal.IsComObject(comObject))
            Marshal.ReleaseComObject(comObject);
    }

    /// <summary>
    /// Whether a rule named <paramref name="ruleName"/> exists for <paramref name="applicationPath"/>.
    /// A dangerous or blank name, or a blank path, answers <c>false</c> without touching the firewall.
    /// </summary>
    /// <exception cref="InvalidOperationException">The firewall could not be read.</exception>
    // Downstream change (#353): upstream looked the rule up by name alone, and Rules.Item(name)
    // returns only the first rule of that name, so every rule is read instead.
    public bool RuleExists(string ruleName, string applicationPath)
    {
        if (!IsValidRuleName(ruleName) || string.IsNullOrWhiteSpace(applicationPath))
            return false;

        object? policy = null;
        try
        {
            policy = GetPolicy();
            var rules = policy.GetType().InvokeMember("Rules",
                System.Reflection.BindingFlags.GetProperty, null, policy, null)!;
            // .NET marshals the collection's _NewEnum as an IEnumerator, not IEnumVARIANT.
            var enumerator = (System.Collections.IEnumerator)rules.GetType().InvokeMember("_NewEnum",
                System.Reflection.BindingFlags.GetProperty, null, rules, null)!;

            while (enumerator.MoveNext())
            {
                var rule = enumerator.Current;
                if (rule is null)
                    continue;

                try
                {
                    if (FirewallRuleMatch.IsOwnRule(ReadRule(rule), ruleName, applicationPath))
                        return true;
                }
                catch (Exception ex)
                {
                    // One unreadable rule (another program's, malformed) must not fail the whole
                    // check; at worst this app adds a rule it did not strictly need.
                    Logger.Warning(ex, "Skipped an unreadable firewall rule");
                }
                finally
                {
                    Release(rule);
                }
            }

            return false;
        }
        catch (Exception ex)
        {
            Logger.Error(ex, $"Failed to check firewall rule existence for rule: {ruleName}");
            throw new InvalidOperationException($"Failed to check firewall rule existence: {ex.Message}", ex);
        }
        finally
        {
            Release(policy);
        }
    }

    private static FirewallRuleInfo ReadRule(object rule)
    {
        object? Get(string name) => rule.GetType().InvokeMember(name,
            System.Reflection.BindingFlags.GetProperty, null, rule, null);

        return new FirewallRuleInfo(Get("Name") as string, Get("ApplicationName") as string);
    }

    public void CreateUdpRule(string ruleName, string applicationPath, int port = 0)
    {
        ValidateInputs(ruleName, applicationPath);

        object? policy = null;
        object? rule = null;

        try
        {
            policy = GetPolicy();
            rule = CreateComObject("HNetCfg.FWRule", "Windows Firewall Rule COM interface not available");

            // Set rule properties using reflection for better error handling
            SetRuleProperty(rule, "Name", ruleName);
            SetRuleProperty(rule, "ApplicationName", applicationPath);
            SetRuleProperty(rule, "Protocol", 17); // UDP
            SetRuleProperty(rule, "Direction", 1); // Inbound
            SetRuleProperty(rule, "Action", 1);    // Allow
            SetRuleProperty(rule, "Enabled", true);
            SetRuleProperty(rule, "Profiles", 7);  // Domain|Private|Public

            // Set specific port if provided
            if (port is > 0 and <= 65535)
            {
                SetRuleProperty(rule, "LocalPorts", port.ToString(CultureInfo.InvariantCulture));
            }

            // Add rule to policy
            var rules = policy.GetType().InvokeMember("Rules",
                System.Reflection.BindingFlags.GetProperty, null, policy, null)!;
            rules.GetType().InvokeMember("Add",
                System.Reflection.BindingFlags.InvokeMethod, null, rules, [rule]);
        }
        catch (Exception ex)
        {
            Logger.Error(ex, $"Failed to create firewall rule '{ruleName}' for application: {applicationPath}");
            throw new InvalidOperationException($"Failed to create firewall rule '{ruleName}': {ex.Message}", ex);
        }
        finally
        {
            Release(rule);
            Release(policy);
        }
    }

    private static void SetRuleProperty(object rule, string propertyName, object value)
    {
        try
        {
            rule.GetType().InvokeMember(propertyName,
                System.Reflection.BindingFlags.SetProperty, null, rule, [value]);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Failed to set firewall rule property '{propertyName}': {ex.Message}", ex);
        }
    }

    private static bool IsValidRuleName(string ruleName)
    {
        if (string.IsNullOrWhiteSpace(ruleName))
            return false;

        // Check for potentially dangerous characters that could be used for injection
        var invalidChars = new char[] { '<', '>', '|', '&', ';', '$', '`', '\0', '\r', '\n' };
        return !ruleName.Any(c => invalidChars.Contains(c)) && ruleName.Length <= 255;
    }

    private static void ValidateInputs(string ruleName, string applicationPath)
    {
        if (!IsValidRuleName(ruleName))
            throw new ArgumentException("Invalid firewall rule name. Rule names must be non-empty, under 256 characters, and not contain special characters.", nameof(ruleName));

        if (string.IsNullOrWhiteSpace(applicationPath))
            throw new ArgumentException("Application path cannot be null or empty.", nameof(applicationPath));

        if (!File.Exists(applicationPath))
            throw new ArgumentException($"Application file not found: {applicationPath}", nameof(applicationPath));

        if (!Path.GetExtension(applicationPath).Equals(".exe", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Application path must point to an executable (.exe) file.", nameof(applicationPath));
    }
}
