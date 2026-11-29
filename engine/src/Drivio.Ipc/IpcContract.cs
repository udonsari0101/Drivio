using System.Reflection;

namespace Drivio.Ipc;

/// <summary>
/// Checks the tables of all channels against the rules of the protocol. Pure; intended for the contract test
/// of this assembly and for a start-up assertion in debug builds.
/// </summary>
public static class IpcContract
{
    /// <summary>
    /// Verifies the method and event tables.
    /// </summary>
    /// <remarks>
    /// Rules checked, per channel:
    /// <list type="bullet">
    /// <item><description>names are not empty, lower case, dot-separated, and unique among the methods and events of the channel;</description></item>
    /// <item><description>every request, response, event and progress payload type is part of the channel's JSON contract;</description></item>
    /// <item><description>exactly one method is the hello on the control and service channels, none on the shell channel;</description></item>
    /// <item><description>a progress event is marked as such and belongs to no topic;</description></item>
    /// <item><description>a method that is accepted after a refused hello (<see cref="IpcMethodTraits.AllowedAfterRefusedHello"/>)
    /// belongs to the control channel, is not the hello itself, and carries no secrets;</description></item>
    /// <item><description>secrets rule: no response type and no event payload type contains a type of
    /// <see cref="IpcSecretPolicy.SecretBearingTypes"/>, and a request type contains one only when its method
    /// is marked <see cref="IpcMethodTraits.CarriesSecrets"/>.</description></item>
    /// </list>
    /// </remarks>
    /// <returns>One line of English text per violation; empty when the tables are consistent. Never <see langword="null"/>.</returns>
    public static IReadOnlyList<string> Verify()
    {
        var problems = new List<string>();
        VerifyChannel(IpcChannel.Control, ControlMethods.All, ControlEvents.All, expectHello: true, problems);
        VerifyChannel(IpcChannel.Shell, ShellMethods.All, ShellEvents.All, expectHello: false, problems);
        VerifyChannel(
            IpcChannel.Service,
            ServiceMethods.All.Concat(ServiceMethods.Forwarded).ToArray(),
            ServiceEvents.All,
            expectHello: true,
            problems);
        return problems.AsReadOnly();
    }

    /// <summary>Tells whether a payload type can hold a secret: whether it is, or contains in the types of its public properties (collections, dictionaries and nullable wrappers looked through), a type of <see cref="IpcSecretPolicy.SecretBearingTypes"/>.</summary>
    /// <param name="payloadType">The type to examine; must not be <see langword="null"/>.</param>
    /// <returns><see langword="true"/> when a secret-bearing type is reachable.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="payloadType"/> is <see langword="null"/>.</exception>
    public static bool CanHoldSecrets(Type payloadType)
    {
        ArgumentNullException.ThrowIfNull(payloadType);
        return FindSecretBearingType(payloadType, []) is not null;
    }

    private static void VerifyChannel(
        IpcChannel channel,
        IReadOnlyList<IpcMethod> methods,
        IReadOnlyList<IpcEvent> events,
        bool expectHello,
        List<string> problems)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        int hellos = 0;

        foreach (IpcMethod method in methods)
        {
            CheckName(channel, method.Name, names, problems);
            CheckKnown(channel, method.Name, "request", method.RequestType, problems);
            CheckKnown(channel, method.Name, "response", method.ResponseType, problems);

            if ((method.Traits & IpcMethodTraits.Handshake) != 0)
            {
                hellos++;
            }

            if ((method.Traits & IpcMethodTraits.AllowedAfterRefusedHello) != 0
                && (channel != IpcChannel.Control || method.CarriesSecrets || (method.Traits & IpcMethodTraits.Handshake) != 0))
            {
                problems.Add($"{channel}: {method.Name} must not be accepted after a refused hello.");
            }

            if (method.Progress is { } progress)
            {
                CheckKnown(channel, method.Name, "progress", progress.PayloadType, problems);
                if (!progress.IsProgress)
                {
                    problems.Add($"{channel}: the progress event of {method.Name} is not marked as a progress event.");
                }
            }

            Type? inResponse = FindSecretBearingType(method.ResponseType, []);
            if (inResponse is not null)
            {
                problems.Add($"{channel}: the response of {method.Name} can hold a secret ({inResponse.Name}).");
            }

            Type? inRequest = FindSecretBearingType(method.RequestType, []);
            if (inRequest is not null && !method.CarriesSecrets)
            {
                problems.Add($"{channel}: the request of {method.Name} can hold a secret ({inRequest.Name}) but the method is not marked.");
            }

            if (inRequest is null && method.CarriesSecrets)
            {
                problems.Add($"{channel}: {method.Name} is marked as carrying secrets but its request cannot hold one.");
            }
        }

        foreach (IpcEvent definition in events)
        {
            CheckName(channel, definition.Name, names, problems);
            CheckKnown(channel, definition.Name, "event", definition.PayloadType, problems);

            if (definition.IsProgress && definition.Topic != IpcEventTopics.None)
            {
                problems.Add($"{channel}: the progress event {definition.Name} must not belong to a topic.");
            }

            Type? secret = FindSecretBearingType(definition.PayloadType, []);
            if (secret is not null)
            {
                problems.Add($"{channel}: the event {definition.Name} can hold a secret ({secret.Name}).");
            }
        }

        if (hellos != (expectHello ? 1 : 0))
        {
            problems.Add($"{channel}: expected {(expectHello ? "one hello method" : "no hello method")}, found {hellos}.");
        }
    }

    private static void CheckName(IpcChannel channel, string name, HashSet<string> names, List<string> problems)
    {
        bool wellFormed = name.Length > 0 && name[0] != '.' && name[^1] != '.' && !name.Contains("..", StringComparison.Ordinal);
        foreach (char c in name)
        {
            wellFormed &= c == '.' || char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c);
        }

        if (!wellFormed)
        {
            problems.Add($"{channel}: the name '{name}' is not dot-separated lower-case words.");
        }

        if (!names.Add(name))
        {
            problems.Add($"{channel}: the name '{name}' is used twice.");
        }
    }

    private static void CheckKnown(IpcChannel channel, string name, string role, Type type, List<string> problems)
    {
        if (!IpcSerializer.IsKnown(channel, type))
        {
            problems.Add($"{channel}: the {role} type of {name} ({type}) is not part of the channel's JSON contract.");
        }
    }

    private static Type? FindSecretBearingType(Type type, HashSet<Type> visited)
    {
        Type? underlying = Nullable.GetUnderlyingType(type);
        if (underlying is not null)
        {
            return FindSecretBearingType(underlying, visited);
        }

        if (type.IsArray)
        {
            return FindSecretBearingType(type.GetElementType()!, visited);
        }

        if (!visited.Add(type))
        {
            return null;
        }

        foreach (Type secret in IpcSecretPolicy.SecretBearingTypes)
        {
            if (secret == type)
            {
                return secret;
            }
        }

        if (type.IsPrimitive || type.IsEnum || type == typeof(string) || type.Namespace == "System")
        {
            return null;
        }

        if (type.IsGenericType)
        {
            foreach (Type argument in type.GetGenericArguments())
            {
                Type? found = FindSecretBearingType(argument, visited);
                if (found is not null)
                {
                    return found;
                }
            }
        }

        if (type.Namespace is null || !type.Namespace.StartsWith("Drivio.", StringComparison.Ordinal))
        {
            return null;
        }

        foreach (PropertyInfo property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (property.GetIndexParameters().Length > 0)
            {
                continue;
            }

            Type? found = FindSecretBearingType(property.PropertyType, visited);
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }
}
