namespace Drivio.Core.Policy;

/// <summary>
/// Loads the machine policy an administrator set on this computer. The contract lives in
/// <c>Drivio.Core</c> but the loading is an implementation concern (file access, an access-control check):
/// <c>Drivio.Core</c> itself performs no I/O, so the engine supplies the implementation.
/// </summary>
/// <remarks>
/// <para><b>Fail open, fail safe.</b> A missing, untrusted or malformed policy must never leave a machine
/// locked out of adding drives, so every such case loads as <see langword="null"/> - the product's behaviour
/// without any policy. Specifically:</para>
/// <list type="bullet">
/// <item><description>an absent policy file loads as <see langword="null"/>;</description></item>
/// <item><description>a policy file a standard user could write (one whose write, modify, full-control,
/// take-ownership or change-permissions access is granted to a principal other than the well-known
/// administrators group and the local system account) is not trusted and loads as <see langword="null"/>,
/// so that a standard user cannot drop or edit a policy;</description></item>
/// <item><description>a malformed policy file loads as <see langword="null"/> (fail-open), and the engine is
/// expected to log a warning and raise a notice so the administrator sees that the file was not applied.</description></item>
/// </list>
/// </remarks>
public interface IMachinePolicySource
{
    /// <summary>Loads the machine policy.</summary>
    /// <returns>The policy, or <see langword="null"/> when there is none, when the file is not trusted, or when it is malformed (see the type remarks). Never throws for those cases.</returns>
    MachinePolicy? Load();
}

/// <summary>A policy source that never has a policy; the permissive default for an engine built without one.</summary>
public sealed class NullMachinePolicySource : IMachinePolicySource
{
    /// <summary>The single instance.</summary>
    public static NullMachinePolicySource Instance { get; } = new();

    private NullMachinePolicySource()
    {
    }

    /// <inheritdoc />
    public MachinePolicy? Load() => null;
}
