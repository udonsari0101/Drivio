using System.IO;
using System.Reflection;
using Microsoft.Extensions.Logging;
using Drivio.Core.Engine;

namespace Drivio.App.Engine;

/// <summary>
/// Finds the in-memory fake engine of the test kit next to the executable and creates it - by reflection
/// only, so that the application never depends on the kit at compile time and a release build (which does
/// not ship the kit) has no fake engine at all.
/// </summary>
internal static class FakeEngineLoader
{
    /// <summary>The file name of the test kit's assembly.</summary>
    public const string AssemblyFileName = "Drivio.Testing.dll";

    /// <summary>The simple name of the fake engine type.</summary>
    public const string TypeName = "FakeDrivioEngine";

    /// <summary>Names of static factory members that create a fake engine filled with sample drives, tried in this order.</summary>
    private static readonly string[] SampleFactoryNames = ["CreateSample", "CreateWithSampleDrives", "CreateDemo", "CreateDefault"];

    /// <summary>Tells whether the kit's assembly lies in a folder.</summary>
    /// <param name="directory">The folder of the executable.</param>
    /// <returns><see langword="true"/> when the file exists.</returns>
    public static bool IsAvailable(string directory) => File.Exists(Path.Combine(directory, AssemblyFileName));

    /// <summary>Creates the fake engine.</summary>
    /// <param name="directory">The folder of the executable.</param>
    /// <param name="loggerFactory">Passed to the engine's constructor when it takes one.</param>
    /// <returns>The engine.</returns>
    /// <exception cref="InvalidOperationException">The assembly or a usable type or constructor is missing.</exception>
    public static IDrivioEngine Create(string directory, ILoggerFactory loggerFactory)
    {
        ArgumentNullException.ThrowIfNull(directory);
        ArgumentNullException.ThrowIfNull(loggerFactory);

        string path = Path.Combine(directory, AssemblyFileName);
        if (!File.Exists(path))
        {
            throw new InvalidOperationException($"The fake engine needs {AssemblyFileName} next to the executable.");
        }

        Assembly assembly = Assembly.LoadFrom(path);
        Type type = FindEngineType(assembly)
            ?? throw new InvalidOperationException($"{AssemblyFileName} contains no {TypeName} that implements {nameof(IDrivioEngine)}.");

        foreach (string name in SampleFactoryNames)
        {
            MethodInfo? factory = type.GetMethod(name, BindingFlags.Public | BindingFlags.Static);
            if (factory is not null && typeof(IDrivioEngine).IsAssignableFrom(factory.ReturnType)
                && TryBuildArguments(factory.GetParameters(), loggerFactory, out object?[]? factoryArguments))
            {
                return (IDrivioEngine)factory.Invoke(null, factoryArguments)!;
            }
        }

        foreach (ConstructorInfo constructor in type.GetConstructors().OrderBy(candidate => candidate.GetParameters().Length))
        {
            if (TryBuildArguments(constructor.GetParameters(), loggerFactory, out object?[]? arguments))
            {
                return (IDrivioEngine)constructor.Invoke(arguments);
            }
        }

        throw new InvalidOperationException($"{TypeName} has no constructor the application can call.");
    }

    /// <summary>Finds the fake engine type of an assembly.</summary>
    /// <param name="assembly">The assembly.</param>
    /// <returns>The type, or <see langword="null"/>.</returns>
    internal static Type? FindEngineType(Assembly assembly)
    {
        Type[] types;
        try
        {
            types = assembly.GetExportedTypes();
        }
        catch (ReflectionTypeLoadException exception)
        {
            types = exception.Types.Where(type => type is not null).Select(type => type!).ToArray();
        }

        return types.FirstOrDefault(type => type.Name == TypeName && type is { IsClass: true, IsAbstract: false }
            && typeof(IDrivioEngine).IsAssignableFrom(type));
    }

    /// <summary>Fills the options of the fake engine that the application knows: sample drives and a logger.</summary>
    /// <param name="options">The options object.</param>
    /// <param name="loggerFactory">Logging.</param>
    /// <returns>The options object.</returns>
    internal static object CreateOptions(object options, ILoggerFactory loggerFactory)
    {
        Type type = options.GetType();
        if (type.GetProperty("Drives") is { CanWrite: true } drives
            && drives.PropertyType.IsAssignableFrom(typeof(IReadOnlyList<Drivio.Core.Drives.DriveDefinition>)))
        {
            drives.SetValue(options, SampleDrives.Create(TimeProvider.System.GetUtcNow()));
        }

        if (type.GetProperty("Logger") is { CanWrite: true } logger && logger.PropertyType == typeof(ILogger))
        {
            logger.SetValue(options, loggerFactory.CreateLogger("Drivio.FakeEngine"));
        }

        return options;
    }

    /// <summary>Supplies the arguments of a member whose parameters are optional or of a type the application has.</summary>
    internal static bool TryBuildArguments(ParameterInfo[] parameters, ILoggerFactory loggerFactory, out object?[]? arguments)
    {
        arguments = new object?[parameters.Length];
        for (int index = 0; index < parameters.Length; index++)
        {
            ParameterInfo parameter = parameters[index];
            if (parameter.ParameterType == typeof(ILoggerFactory))
            {
                arguments[index] = loggerFactory;
            }
            else if (parameter.ParameterType == typeof(TimeProvider))
            {
                arguments[index] = TimeProvider.System;
            }
            else if (parameter.ParameterType.Name.EndsWith("Options", StringComparison.Ordinal)
                && parameter.ParameterType.GetConstructor(Type.EmptyTypes) is { } optionsConstructor)
            {
                arguments[index] = CreateOptions(optionsConstructor.Invoke(null), loggerFactory);
            }
            else if (parameter.HasDefaultValue)
            {
                arguments[index] = parameter.DefaultValue;
            }
            else if (parameter.ParameterType == typeof(CancellationToken))
            {
                arguments[index] = CancellationToken.None;
            }
            else
            {
                arguments = null;
                return false;
            }
        }

        return true;
    }
}
