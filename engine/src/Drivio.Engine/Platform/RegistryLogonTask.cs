using System.Runtime.InteropServices;
using System.Security.Principal;
using Drivio.Core.Settings;
using Microsoft.Win32;

namespace Drivio.Engine.Platform;

internal interface ILogonTask
{
    string? RegisteredPath { get; }
    AutostartState Read(string path);
    void Register(string path, string? previousPath);
    void Remove(string path);
}

/// <summary>Optional, visible Task Scheduler entry for the interactive Windows user, without elevation.</summary>
internal sealed class RegistryLogonTask(RegistryKey hive, string? profileSid = null) : ILogonTask
{
    private const string Key = @"Software\Drivio";
    private const string Marker = "LogonTaskApplication";
    private const string Description = "Start Drivio at sign-in for this user.";
    private const int InteractiveToken = 3;
    private const int Create = 2;
    private const int Update = 4;

    public string? RegisteredPath
    {
        get
        {
            using RegistryKey? key = hive.OpenSubKey(Key);
            return key?.GetValue(Marker, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
        }
    }

    private static string CurrentSid()
    {
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        return identity.User?.Value ?? throw new IOException("No Windows user is signed in.");
    }

    // Only contact Task Scheduler for a user who chose this option. Never replace an unrelated task.
    private AutostartState Access(string? expected, string? install, bool remove)
    {
        string sid = profileSid ?? CurrentSid();
        string name = "Drivio Sign-in " + sid;
        try
        {
            Type type = Type.GetTypeFromProgID("Schedule.Service", throwOnError: true)!;
            dynamic service = Activator.CreateInstance(type)!;
            service.Connect();
            dynamic folder = service.GetFolder(@"\");
            dynamic? task;
            try
            {
                task = folder.GetTask(name);
            }
            catch (Exception ex) when (ex.HResult == unchecked((int)0x80070002))
            {
                task = null;
            }

            if (task is not null)
            {
                dynamic definition = task.Definition;
                if (expected is null || definition.RegistrationInfo.Description != Description
                    || definition.Actions.Count != 1 || definition.Actions[1].Type != 0
                    || !string.Equals((string)definition.Actions[1].Path, expected, StringComparison.OrdinalIgnoreCase)
                    || definition.Actions[1].Arguments != "--background")
                    throw new IOException("A different task is using the Drivio sign-in name.");
                if (remove)
                    folder.DeleteTask(name, 0);
                else if (install is null || !task.Enabled)
                    return task.Enabled ? AutostartState.Enabled : AutostartState.DisabledInWindows;
            }

            if (install is null)
                return AutostartState.NotRegistered;

            object plan = CreatePlan(service, sid, install);
            folder.RegisterTaskDefinition(name, plan, task is null ? Create : Update, sid, null, InteractiveToken, null);
            return AutostartState.Enabled;
        }
        catch (Exception ex) when (ex is COMException or TypeLoadException or InvalidCastException
            or System.Reflection.TargetInvocationException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
        {
            throw new IOException("Windows Task Scheduler could not update the Drivio sign-in task.", ex);
        }
    }

    internal static object CreatePlan(dynamic service, string sid, string install)
    {
        dynamic plan = service.NewTask(0);
        plan.RegistrationInfo.Description = Description;
        plan.Principal.UserId = sid;
        plan.Principal.LogonType = InteractiveToken;
        plan.Principal.RunLevel = 0;
        plan.Settings.DisallowStartIfOnBatteries = false;
        plan.Settings.StopIfGoingOnBatteries = false;
        plan.Settings.ExecutionTimeLimit = "PT0S";
        plan.Settings.MultipleInstances = 2; // IgnoreNew
        plan.Triggers.Create(9).UserId = sid; // TASK_TRIGGER_LOGON
        dynamic action = plan.Actions.Create(0);
        action.Path = install;
        action.Arguments = "--background";
        action.WorkingDirectory = Path.GetDirectoryName(install);
        return plan;
    }

    public AutostartState Read(string path) => Access(path, null, false);

    public void Register(string path, string? previousPath)
    {
        using RegistryKey key = hive.CreateSubKey(Key);
        if (Access(previousPath, path, false) != AutostartState.Enabled)
            throw new IOException("The sign-in task is disabled in Task Scheduler.");
        try
        {
            key.SetValue(Marker, path, RegistryValueKind.String);
        }
        catch
        {
            Access(path, previousPath, previousPath is null);
            throw;
        }
    }

    public void Remove(string path)
    {
        using RegistryKey? key = hive.OpenSubKey(Key, writable: true);
        Access(path, null, true);
        key?.DeleteValue(Marker, throwOnMissingValue: false);
    }
}
