using System.Diagnostics.CodeAnalysis;
using Xunit;
using Xunit.Abstractions;
using Xunit.Sdk;

namespace Drivio.Testing.Conformance;

/// <summary>
/// Thrown by a test to end it as "skipped" with a reason. Honoured by tests marked
/// <see cref="SkippableFactAttribute"/> or <see cref="SkippableTheoryAttribute"/>; in any other test it is an
/// ordinary failure, so a skip can never pass silently.
/// </summary>
public sealed class SkipTestException : Exception
{
    /// <summary>Creates the exception.</summary>
    /// <param name="reason">Why the test does not apply; shown in the test report.</param>
    public SkipTestException(string reason)
        : base(reason)
    {
    }
}

/// <summary>Ends the running test as skipped. Only for tests marked <see cref="SkippableFactAttribute"/> or <see cref="SkippableTheoryAttribute"/>.</summary>
public static class TestSkip
{
    /// <summary>Skips the running test.</summary>
    /// <param name="reason">Why the test does not apply.</param>
    /// <exception cref="SkipTestException">Always.</exception>
    [DoesNotReturn]
    public static void Now(string reason) => throw new SkipTestException(reason);

    /// <summary>Skips the running test when a condition holds.</summary>
    /// <param name="condition">True to skip.</param>
    /// <param name="reason">Why the test does not apply.</param>
    public static void When([DoesNotReturnIf(true)] bool condition, string reason)
    {
        if (condition)
        {
            throw new SkipTestException(reason);
        }
    }

    /// <summary>Skips the running test unless a condition holds.</summary>
    /// <param name="condition">False to skip.</param>
    /// <param name="reason">Why the test does not apply.</param>
    public static void Unless([DoesNotReturnIf(false)] bool condition, string reason) => When(!condition, reason);
}

/// <summary>A fact that may decide at run time that it does not apply: throwing <see cref="SkipTestException"/> reports it as skipped.</summary>
[AttributeUsage(AttributeTargets.Method)]
[XunitTestCaseDiscoverer("Drivio.Testing.Conformance.SkippableFactDiscoverer", "Drivio.Testing")]
public sealed class SkippableFactAttribute : FactAttribute
{
}

/// <summary>A theory whose rows may decide at run time that they do not apply: throwing <see cref="SkipTestException"/> reports the row as skipped.</summary>
[AttributeUsage(AttributeTargets.Method)]
[XunitTestCaseDiscoverer("Drivio.Testing.Conformance.SkippableTheoryDiscoverer", "Drivio.Testing")]
public sealed class SkippableTheoryAttribute : TheoryAttribute
{
}

/// <summary>Creates the test case of a <see cref="SkippableFactAttribute"/>. Used by the test framework.</summary>
public sealed class SkippableFactDiscoverer : IXunitTestCaseDiscoverer
{
    private readonly IMessageSink _diagnosticMessageSink;

    /// <summary>Creates the discoverer.</summary>
    /// <param name="diagnosticMessageSink">Receives diagnostic messages.</param>
    public SkippableFactDiscoverer(IMessageSink diagnosticMessageSink) => _diagnosticMessageSink = diagnosticMessageSink;

    /// <inheritdoc />
    public IEnumerable<IXunitTestCase> Discover(ITestFrameworkDiscoveryOptions discoveryOptions, ITestMethod testMethod, IAttributeInfo factAttribute)
    {
        ArgumentNullException.ThrowIfNull(discoveryOptions);
        return
        [
            new SkippableTestCase(
                _diagnosticMessageSink, discoveryOptions.MethodDisplayOrDefault(), discoveryOptions.MethodDisplayOptionsOrDefault(), testMethod),
        ];
    }
}

/// <summary>Creates the test cases of a <see cref="SkippableTheoryAttribute"/>. Used by the test framework.</summary>
public sealed class SkippableTheoryDiscoverer : TheoryDiscoverer
{
    /// <summary>Creates the discoverer.</summary>
    /// <param name="diagnosticMessageSink">Receives diagnostic messages.</param>
    public SkippableTheoryDiscoverer(IMessageSink diagnosticMessageSink)
        : base(diagnosticMessageSink)
    {
    }

    /// <inheritdoc />
    protected override IEnumerable<IXunitTestCase> CreateTestCasesForDataRow(
        ITestFrameworkDiscoveryOptions discoveryOptions, ITestMethod testMethod, IAttributeInfo theoryAttribute, object[] dataRow)
    {
        ArgumentNullException.ThrowIfNull(discoveryOptions);
        return
        [
            new SkippableTestCase(
                DiagnosticMessageSink, discoveryOptions.MethodDisplayOrDefault(), discoveryOptions.MethodDisplayOptionsOrDefault(), testMethod, dataRow),
        ];
    }

    /// <inheritdoc />
    protected override IEnumerable<IXunitTestCase> CreateTestCasesForTheory(
        ITestFrameworkDiscoveryOptions discoveryOptions, ITestMethod testMethod, IAttributeInfo theoryAttribute)
    {
        ArgumentNullException.ThrowIfNull(discoveryOptions);
        return
        [
            new SkippableTheoryTestCase(
                DiagnosticMessageSink, discoveryOptions.MethodDisplayOrDefault(), discoveryOptions.MethodDisplayOptionsOrDefault(), testMethod),
        ];
    }
}

/// <summary>A test case that reports a <see cref="SkipTestException"/> as "skipped". Used by the test framework.</summary>
public sealed class SkippableTestCase : XunitTestCase
{
    /// <summary>For the test framework's de-serialiser only.</summary>
    [Obsolete("Called by the de-serialiser; not for direct use.", error: true)]
    public SkippableTestCase()
    {
    }

    /// <summary>Creates the test case.</summary>
    /// <param name="diagnosticMessageSink">Receives diagnostic messages.</param>
    /// <param name="defaultMethodDisplay">How the method is displayed.</param>
    /// <param name="defaultMethodDisplayOptions">Display options.</param>
    /// <param name="testMethod">The test method.</param>
    /// <param name="testMethodArguments">The arguments of a theory row; <see langword="null"/> for a fact.</param>
    public SkippableTestCase(
        IMessageSink diagnosticMessageSink,
        TestMethodDisplay defaultMethodDisplay,
        TestMethodDisplayOptions defaultMethodDisplayOptions,
        ITestMethod testMethod,
        object[]? testMethodArguments = null)
        : base(diagnosticMessageSink, defaultMethodDisplay, defaultMethodDisplayOptions, testMethod, testMethodArguments)
    {
    }

    /// <inheritdoc />
    public override async Task<RunSummary> RunAsync(
        IMessageSink diagnosticMessageSink,
        IMessageBus messageBus,
        object[] constructorArguments,
        ExceptionAggregator aggregator,
        CancellationTokenSource cancellationTokenSource)
    {
        using var bus = new SkippableMessageBus(messageBus);
        RunSummary summary = await base.RunAsync(diagnosticMessageSink, bus, constructorArguments, aggregator, cancellationTokenSource).ConfigureAwait(false);
        return bus.Adjust(summary);
    }
}

/// <summary>A theory enumerated at run time whose rows report a <see cref="SkipTestException"/> as "skipped". Used by the test framework.</summary>
public sealed class SkippableTheoryTestCase : XunitTheoryTestCase
{
    /// <summary>For the test framework's de-serialiser only.</summary>
    [Obsolete("Called by the de-serialiser; not for direct use.", error: true)]
    public SkippableTheoryTestCase()
    {
    }

    /// <summary>Creates the test case.</summary>
    /// <param name="diagnosticMessageSink">Receives diagnostic messages.</param>
    /// <param name="defaultMethodDisplay">How the method is displayed.</param>
    /// <param name="defaultMethodDisplayOptions">Display options.</param>
    /// <param name="testMethod">The test method.</param>
    public SkippableTheoryTestCase(
        IMessageSink diagnosticMessageSink,
        TestMethodDisplay defaultMethodDisplay,
        TestMethodDisplayOptions defaultMethodDisplayOptions,
        ITestMethod testMethod)
        : base(diagnosticMessageSink, defaultMethodDisplay, defaultMethodDisplayOptions, testMethod)
    {
    }

    /// <inheritdoc />
    public override async Task<RunSummary> RunAsync(
        IMessageSink diagnosticMessageSink,
        IMessageBus messageBus,
        object[] constructorArguments,
        ExceptionAggregator aggregator,
        CancellationTokenSource cancellationTokenSource)
    {
        using var bus = new SkippableMessageBus(messageBus);
        RunSummary summary = await base.RunAsync(diagnosticMessageSink, bus, constructorArguments, aggregator, cancellationTokenSource).ConfigureAwait(false);
        return bus.Adjust(summary);
    }
}

/// <summary>Turns the failure message of a test that threw <see cref="SkipTestException"/> into a skip message.</summary>
internal sealed class SkippableMessageBus(IMessageBus inner) : IMessageBus
{
    private int _skipped;

    public bool QueueMessage(IMessageSinkMessage message)
    {
        if (message is ITestFailed failed && failed.ExceptionTypes is [{ } type, ..] && type == typeof(SkipTestException).FullName)
        {
            Interlocked.Increment(ref _skipped);
            string reason = failed.Messages is [{ } text, ..] ? text : "skipped";
            return inner.QueueMessage(new TestSkipped(failed.Test, reason));
        }

        return inner.QueueMessage(message);
    }

    public RunSummary Adjust(RunSummary summary)
    {
        int skipped = Volatile.Read(ref _skipped);
        summary.Failed -= skipped;
        summary.Skipped += skipped;
        return summary;
    }

    public void Dispose()
    {
    }
}
