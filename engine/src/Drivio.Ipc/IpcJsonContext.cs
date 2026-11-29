using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Drivio.Core.Capabilities;
using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.FileSystem;
using Drivio.Core.Hosting;
using Drivio.Core.Policy;
using Drivio.Core.Providers;
using Drivio.Core.Security;
using Drivio.Core.Settings;
using Drivio.Core.Storage;
using Drivio.Core.Transfer;
using Drivio.Ipc.Messages;

namespace Drivio.Ipc;

/// <summary>
/// The JSON contract of the control and service channels, generated at compile time: the envelope and every
/// request, response and event payload of <see cref="ControlMethods"/>, <see cref="ControlEvents"/>,
/// <see cref="ServiceMethods"/> and <see cref="ServiceEvents"/>, with everything those records contain. The
/// records of the activation exchange between two launches of the user interface are included as well.
/// </summary>
/// <remarks>
/// <para><b>Conventions.</b> Member names are written in camel case (<c>driveId</c>); dictionary keys are
/// written as they are. Enumeration values are written as their member names, flag combinations as names
/// separated by a comma and a space. Times are ISO 8601 with offset, durations <c>[d.]hh:mm:ss[.fffffff]</c>,
/// ids the 36-character hyphenated form. Members with the value <see langword="null"/> are written (as
/// <c>null</c>), except in the envelope, where absent members are omitted. Numbers are JSON numbers, never
/// strings. Output is not indented.</para>
/// <para><b>Reading.</b> Unknown members are ignored; a missing member takes the default of its type or the
/// default its record declares; a missing member that a record marks as required makes the payload invalid
/// (<see cref="IpcErrorCode.InvalidPayload"/>). Comments and trailing commas are not accepted. Member names
/// are matched exactly.</para>
/// <para><b>Use.</b> Only through this context (or <see cref="IpcSerializer"/>): no reflection-based
/// serialisation takes part in the protocol, so the set of types that can cross a pipe is exactly the set
/// listed here.</para>
/// </remarks>
[JsonSourceGenerationOptions(
    GenerationMode = JsonSourceGenerationMode.Metadata,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true,
    WriteIndented = false,
    DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip,
    NumberHandling = JsonNumberHandling.Strict,
    ReadCommentHandling = JsonCommentHandling.Disallow,
    AllowTrailingCommas = false,
    PropertyNameCaseInsensitive = false)]

// ---- envelope
[JsonSerializable(typeof(IpcEnvelope))]
[JsonSerializable(typeof(IpcError))]

// ---- common
[JsonSerializable(typeof(EmptyRequest))]
[JsonSerializable(typeof(DriveRequest))]
[JsonSerializable(typeof(PathRequest))]
[JsonSerializable(typeof(SecretKeysResponse))]
[JsonSerializable(typeof(CountProgress))]
[JsonSerializable(typeof(EngineResult))]
[JsonSerializable(typeof(ChannelClosing))]

// ---- engine
[JsonSerializable(typeof(HelloRequest))]
[JsonSerializable(typeof(EngineHandshake))]
[JsonSerializable(typeof(EngineStatus))]
[JsonSerializable(typeof(WaitStartedRequest))]
[JsonSerializable(typeof(MachineFacts))]
[JsonSerializable(typeof(MachinePolicy))]
[JsonSerializable(typeof(StorageKindPolicy))]
[JsonSerializable(typeof(ShutdownEngineRequest))]
[JsonSerializable(typeof(ShutdownResult))]
[JsonSerializable(typeof(ShutdownProgress))]
[JsonSerializable(typeof(DiagnosticsRequest))]
[JsonSerializable(typeof(EngineDiagnostics))]
[JsonSerializable(typeof(EnginePing))]
[JsonSerializable(typeof(SubscribeEventsRequest))]
[JsonSerializable(typeof(SubscribeEventsResponse))]

// ---- drives
[JsonSerializable(typeof(DriveListResponse))]
[JsonSerializable(typeof(DriveResponse))]
[JsonSerializable(typeof(AddDriveRequest))]
[JsonSerializable(typeof(UpdateDriveRequest))]
[JsonSerializable(typeof(RemoveDriveRequest))]
[JsonSerializable(typeof(RemoveAllDrivesRequest))]
[JsonSerializable(typeof(ReorderDrivesRequest))]
[JsonSerializable(typeof(ConnectDriveRequest))]
[JsonSerializable(typeof(DisconnectDriveRequest))]
[JsonSerializable(typeof(DisconnectAllDrivesRequest))]
[JsonSerializable(typeof(CanDisconnectRequest))]
[JsonSerializable(typeof(DriveDraft))]
[JsonSerializable(typeof(DriveLettersRequest))]
[JsonSerializable(typeof(DriveLettersResponse))]
[JsonSerializable(typeof(OpenDriveRequest))]
[JsonSerializable(typeof(ListChoicesRequest))]
[JsonSerializable(typeof(BrowseFoldersRequest))]
[JsonSerializable(typeof(ResolveFolderLinkRequest))]
[JsonSerializable(typeof(DriveOperationResult))]
[JsonSerializable(typeof(DriveBatchResult))]
[JsonSerializable(typeof(DisconnectCheck))]
[JsonSerializable(typeof(DriveValidationReport))]
[JsonSerializable(typeof(DriveTestResult))]
[JsonSerializable(typeof(DriveAuthorizationResult))]
[JsonSerializable(typeof(DriveAuthorizationInfo))]
[JsonSerializable(typeof(EngineResult<RemoteChoiceList>))]
[JsonSerializable(typeof(EngineResult<RemoteFolderPage>))]
[JsonSerializable(typeof(EngineResult<RemoteFolderLink>))]
[JsonSerializable(typeof(EngineResult<SpaceInfo>))]
[JsonSerializable(typeof(DriveChange))]

// ---- settings
[JsonSerializable(typeof(AppSettings))]
[JsonSerializable(typeof(UpdateSettingsSectionsRequest))]
[JsonSerializable(typeof(ResetSettingsSectionsRequest))]
[JsonSerializable(typeof(SettingsUpdateResult))]
[JsonSerializable(typeof(SetApplicationSecretRequest))]
[JsonSerializable(typeof(SettingsOutcomeResponse))]
[JsonSerializable(typeof(SystemProxyResponse))]
[JsonSerializable(typeof(CheckProxyRequest))]
[JsonSerializable(typeof(ProxyCheckResult))]
[JsonSerializable(typeof(InstalledBrowsersResponse))]
[JsonSerializable(typeof(AutostartStateResponse))]
[JsonSerializable(typeof(PresentationSettings))]
[JsonSerializable(typeof(LanguagesResponse))]
[JsonSerializable(typeof(ApplyLanguageRequest))]
[JsonSerializable(typeof(ApplyLanguageFileRequest))]
[JsonSerializable(typeof(ApplyFontRequest))]
[JsonSerializable(typeof(LanguageFileResult))]
[JsonSerializable(typeof(UpdateCheckResult))]
[JsonSerializable(typeof(SettingsChanged))]

// ---- lock
[JsonSerializable(typeof(AppLockStatus))]
[JsonSerializable(typeof(SetPinRequest))]
[JsonSerializable(typeof(ChangePinRequest))]
[JsonSerializable(typeof(RemovePinRequest))]
[JsonSerializable(typeof(VerifyPinRequest))]
[JsonSerializable(typeof(PinChangeResult))]
[JsonSerializable(typeof(PinVerificationResult))]
[JsonSerializable(typeof(LockApplicationRequest))]
[JsonSerializable(typeof(AppLockResult))]
[JsonSerializable(typeof(UnlockApplicationRequest))]
[JsonSerializable(typeof(UnlockResult))]
[JsonSerializable(typeof(LockChanged))]

// ---- configuration transfer
[JsonSerializable(typeof(ExportConfigurationRequest))]
[JsonSerializable(typeof(ExportFileResult))]
[JsonSerializable(typeof(InspectConfigurationRequest))]
[JsonSerializable(typeof(BundleInspection))]
[JsonSerializable(typeof(ImportConfigurationRequest))]
[JsonSerializable(typeof(ImportReport))]
[JsonSerializable(typeof(ImportProgress))]

// ---- activity
[JsonSerializable(typeof(SubscribeActivityRequest))]
[JsonSerializable(typeof(SubscribeActivityResponse))]
[JsonSerializable(typeof(UnsubscribeActivityRequest))]
[JsonSerializable(typeof(ActivityQuery))]
[JsonSerializable(typeof(ActivitySnapshotsResponse))]
[JsonSerializable(typeof(TransfersResponse))]
[JsonSerializable(typeof(PendingUploadsResponse))]
[JsonSerializable(typeof(CancelTransferRequest))]
[JsonSerializable(typeof(RetryUploadRequest))]
[JsonSerializable(typeof(UploadRequest))]
[JsonSerializable(typeof(SaveUploadCopyRequest))]
[JsonSerializable(typeof(ActivityActionResult))]
[JsonSerializable(typeof(ActivityBatchResult))]
[JsonSerializable(typeof(SaveStatus))]
[JsonSerializable(typeof(ResolveSavingRequest))]
[JsonSerializable(typeof(ActivityBatch))]

// ---- notices
[JsonSerializable(typeof(RecentNoticesRequest))]
[JsonSerializable(typeof(NoticesResponse))]
[JsonSerializable(typeof(AcknowledgeNoticeRequest))]
[JsonSerializable(typeof(EngineNotice))]

// ---- interactions
[JsonSerializable(typeof(RegisterInteractionHandlerResponse))]
[JsonSerializable(typeof(UnregisterInteractionHandlerRequest))]
[JsonSerializable(typeof(PendingInteractionsResponse))]
[JsonSerializable(typeof(InteractionRequest))]
[JsonSerializable(typeof(InteractionResponse))]
[JsonSerializable(typeof(InteractionStatus))]
[JsonSerializable(typeof(InteractionIdRequest))]
[JsonSerializable(typeof(ExtendInteractionRequest))]
[JsonSerializable(typeof(EngineResult<InteractionStatus>))]

// ---- cache
[JsonSerializable(typeof(CacheStatistics))]
[JsonSerializable(typeof(CachedFilesResponse))]
[JsonSerializable(typeof(CacheDeleteRequest))]
[JsonSerializable(typeof(CacheDeleteResult))]

// ---- items
[JsonSerializable(typeof(ItemStateRequest))]
[JsonSerializable(typeof(ItemStateResult))]
[JsonSerializable(typeof(ItemMenuRequest))]
[JsonSerializable(typeof(ItemMenuResult))]
[JsonSerializable(typeof(ItemOperationRequest))]
[JsonSerializable(typeof(ItemOperationResult))]
[JsonSerializable(typeof(ItemOperationProgress))]
[JsonSerializable(typeof(DriveSpeedTestRequest))]
[JsonSerializable(typeof(DriveSpeedTestControlRequest))]
[JsonSerializable(typeof(DriveSpeedTestProgress))]
[JsonSerializable(typeof(DriveSpeedTestResult))]
[JsonSerializable(typeof(TrashListRequest))]
[JsonSerializable(typeof(TrashActionRequest))]
[JsonSerializable(typeof(ListRevisionsRequest))]
[JsonSerializable(typeof(ObjectRetentionRequest))]
[JsonSerializable(typeof(RevisionActionRequest))]
[JsonSerializable(typeof(CreateShareLinkRequest))]
[JsonSerializable(typeof(RevokeShareLinkRequest))]
[JsonSerializable(typeof(LockItemRequest))]
[JsonSerializable(typeof(UnlockItemRequest))]
[JsonSerializable(typeof(CheckOutActionRequest))]
[JsonSerializable(typeof(ItemCommandRequest))]
[JsonSerializable(typeof(ItemCommandResult))]
[JsonSerializable(typeof(EngineResult<TrashListing>))]
[JsonSerializable(typeof(EngineResult<RevisionListing>))]
[JsonSerializable(typeof(EngineResult<ObjectRetentionInfo>))]
[JsonSerializable(typeof(EngineResult<ItemLinks>))]
[JsonSerializable(typeof(EngineResult<ShareLink>))]
[JsonSerializable(typeof(EngineResult<ItemLockInfo>))]
[JsonSerializable(typeof(EngineResult<CheckOutState>))]

// ---- service channel
[JsonSerializable(typeof(ServiceHelloRequest))]
[JsonSerializable(typeof(ServiceHandshake))]
[JsonSerializable(typeof(ServiceStatus))]
[JsonSerializable(typeof(ServiceSettingsRequest))]
[JsonSerializable(typeof(ServiceDrivesRequest))]
[JsonSerializable(typeof(ServiceDrivesResponse))]
[JsonSerializable(typeof(PutServiceDriveRequest))]
[JsonSerializable(typeof(ServiceDriveRequest))]
[JsonSerializable(typeof(ServiceConnectRequest))]
[JsonSerializable(typeof(ServiceDisconnectRequest))]
[JsonSerializable(typeof(SessionMapRequest))]
[JsonSerializable(typeof(SessionUnmapRequest))]
[JsonSerializable(typeof(SessionMapResult))]
[JsonSerializable(typeof(LanShareRequest))]
[JsonSerializable(typeof(LanShareResult))]

// ---- activation exchange and instance record (hosting)
[JsonSerializable(typeof(ActivationRequest))]
[JsonSerializable(typeof(ActivationResponse))]
[JsonSerializable(typeof(InstanceRecord))]
public sealed partial class IpcJsonContext : JsonSerializerContext
{
}

/// <summary>
/// The JSON contract of the shell channel, generated at compile time and kept apart from
/// <see cref="IpcJsonContext"/> so that the file-manager integration carries only the few types it uses:
/// the envelope, the marker record, and the request, response and progress payloads of
/// <see cref="ShellMethods"/>. The conventions are those of <see cref="IpcJsonContext"/>.
/// </summary>
[JsonSourceGenerationOptions(
    GenerationMode = JsonSourceGenerationMode.Metadata,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true,
    WriteIndented = false,
    DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip,
    NumberHandling = JsonNumberHandling.Strict,
    ReadCommentHandling = JsonCommentHandling.Disallow,
    AllowTrailingCommas = false,
    PropertyNameCaseInsensitive = false)]
[JsonSerializable(typeof(IpcEnvelope))]
[JsonSerializable(typeof(IpcError))]
[JsonSerializable(typeof(ShellMarker))]
[JsonSerializable(typeof(ShellRequest<EmptyRequest>))]
[JsonSerializable(typeof(ShellRequest<ItemStateRequest>))]
[JsonSerializable(typeof(ShellRequest<ItemMenuRequest>))]
[JsonSerializable(typeof(ShellRequest<ItemOperationRequest>))]
[JsonSerializable(typeof(ShellRequest<PathRequest>))]
[JsonSerializable(typeof(ShellRequest<TrashListRequest>))]
[JsonSerializable(typeof(ShellRequest<TrashActionRequest>))]
[JsonSerializable(typeof(ShellRequest<ListRevisionsRequest>))]
[JsonSerializable(typeof(ShellRequest<RevisionActionRequest>))]
[JsonSerializable(typeof(ShellRequest<CreateShareLinkRequest>))]
[JsonSerializable(typeof(ShellRequest<RevokeShareLinkRequest>))]
[JsonSerializable(typeof(ShellRequest<LockItemRequest>))]
[JsonSerializable(typeof(ShellRequest<UnlockItemRequest>))]
[JsonSerializable(typeof(ShellRequest<CheckOutActionRequest>))]
[JsonSerializable(typeof(ShellRequest<ItemCommandRequest>))]
[JsonSerializable(typeof(ShellRequest<ShellDisconnectRequest>))]
[JsonSerializable(typeof(ShellRequest<ShellConnectRequest>))]
[JsonSerializable(typeof(DriveItemCapabilities))]
[JsonSerializable(typeof(ItemStateResult))]
[JsonSerializable(typeof(ItemMenuResult))]
[JsonSerializable(typeof(ItemOperationResult))]
[JsonSerializable(typeof(ItemOperationProgress))]
[JsonSerializable(typeof(ItemCommandResult))]
[JsonSerializable(typeof(EngineResult))]
[JsonSerializable(typeof(EngineResult<TrashListing>))]
[JsonSerializable(typeof(EngineResult<RevisionListing>))]
[JsonSerializable(typeof(EngineResult<ItemLinks>))]
[JsonSerializable(typeof(EngineResult<ShareLink>))]
[JsonSerializable(typeof(EngineResult<ItemLockInfo>))]
[JsonSerializable(typeof(EngineResult<CheckOutState>))]
public sealed partial class ShellJsonContext : JsonSerializerContext
{
}

/// <summary>
/// Turns typed payloads into envelopes and back, and envelopes into frame bodies and back, with the
/// generated contracts only. Pure: no I/O, no shared state.
/// </summary>
public static class IpcSerializer
{
    /// <summary>The contract of a channel.</summary>
    /// <param name="channel">The channel.</param>
    /// <returns><see cref="ShellJsonContext"/> for the shell channel, otherwise <see cref="IpcJsonContext"/>.</returns>
    public static JsonSerializerContext GetContext(IpcChannel channel) =>
        channel == IpcChannel.Shell ? ShellJsonContext.Default : IpcJsonContext.Default;

    /// <summary>Tells whether a type can cross a channel as a payload.</summary>
    /// <param name="channel">The channel.</param>
    /// <param name="type">The type; must not be <see langword="null"/>.</param>
    /// <returns><see langword="true"/> when the channel's contract knows the type.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="type"/> is <see langword="null"/>.</exception>
    public static bool IsKnown(IpcChannel channel, Type type)
    {
        ArgumentNullException.ThrowIfNull(type);
        return GetContext(channel).GetTypeInfo(type) is not null;
    }

    /// <summary>Turns a typed value into a payload.</summary>
    /// <typeparam name="T">The payload type; must be part of the channel's contract.</typeparam>
    /// <param name="channel">The channel.</param>
    /// <param name="value">The value; must not be <see langword="null"/>.</param>
    /// <returns>The payload as a JSON element that owns its data.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="value"/> is <see langword="null"/>.</exception>
    /// <exception cref="NotSupportedException"><typeparamref name="T"/> is not part of the channel's contract.</exception>
    public static JsonElement ToPayload<T>(IpcChannel channel, T value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return JsonSerializer.SerializeToElement(value, GetTypeInfo<T>(channel));
    }

    /// <summary>Turns a payload into a typed value.</summary>
    /// <typeparam name="T">The payload type; must be part of the channel's contract.</typeparam>
    /// <param name="channel">The channel.</param>
    /// <param name="payload">The payload.</param>
    /// <returns>The value.</returns>
    /// <exception cref="JsonException">The payload is not an object of the type, a required member is missing, or the payload is JSON <c>null</c>.</exception>
    /// <exception cref="NotSupportedException"><typeparamref name="T"/> is not part of the channel's contract.</exception>
    /// <remarks>
    /// A payload of <see cref="DriveDraft"/> or <see cref="AppSettings"/> is also accepted in the form of the
    /// first builds of protocol version 1: an object whose only member is <c>draft</c> or <c>settings</c>
    /// holding the record (see <see cref="ControlMethods"/>). Neither record has such a member, so the two
    /// forms cannot be confused.
    /// </remarks>
    public static T FromPayload<T>(IpcChannel channel, JsonElement payload) =>
        UnwrapEarlierForm(typeof(T), payload).Deserialize(GetTypeInfo<T>(channel))
        ?? throw new JsonException($"The payload of type {typeof(T).Name} is null.");

    /// <summary>Creates the request envelope of a method.</summary>
    /// <typeparam name="TRequest">The method's request type.</typeparam>
    /// <typeparam name="TResponse">The method's response type.</typeparam>
    /// <param name="method">The method; must not be <see langword="null"/>.</param>
    /// <param name="id">The request id; positive.</param>
    /// <param name="request">The request payload; must not be <see langword="null"/>.</param>
    /// <returns>The envelope.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="method"/> or <paramref name="request"/> is <see langword="null"/>.</exception>
    public static IpcEnvelope CreateRequest<TRequest, TResponse>(IpcMethod<TRequest, TResponse> method, long id, TRequest request)
    {
        ArgumentNullException.ThrowIfNull(method);
        return IpcEnvelope.Request(id, method.Name, ToPayload(method.Channel, request));
    }

    /// <summary>Creates the successful response envelope of a method.</summary>
    /// <typeparam name="TRequest">The method's request type.</typeparam>
    /// <typeparam name="TResponse">The method's response type.</typeparam>
    /// <param name="method">The method; must not be <see langword="null"/>.</param>
    /// <param name="id">The id of the request answered.</param>
    /// <param name="response">The response payload; must not be <see langword="null"/>.</param>
    /// <returns>The envelope.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="method"/> or <paramref name="response"/> is <see langword="null"/>.</exception>
    public static IpcEnvelope CreateResponse<TRequest, TResponse>(IpcMethod<TRequest, TResponse> method, long id, TResponse response)
    {
        ArgumentNullException.ThrowIfNull(method);
        return IpcEnvelope.Response(id, method.Name, ToPayload(method.Channel, response));
    }

    /// <summary>Creates the envelope of an event.</summary>
    /// <typeparam name="TPayload">The event's payload type.</typeparam>
    /// <param name="definition">The event; must not be <see langword="null"/>.</param>
    /// <param name="payload">The payload; must not be <see langword="null"/>.</param>
    /// <param name="requestId">The id of the running request, for a progress event; otherwise 0.</param>
    /// <returns>The envelope.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="definition"/> or <paramref name="payload"/> is <see langword="null"/>.</exception>
    public static IpcEnvelope CreateEvent<TPayload>(IpcEvent<TPayload> definition, TPayload payload, long requestId = 0)
    {
        ArgumentNullException.ThrowIfNull(definition);
        return IpcEnvelope.Event(definition.Name, ToPayload(definition.Channel, payload), requestId);
    }

    /// <summary>Writes an envelope as a frame body.</summary>
    /// <param name="envelope">The envelope; must not be <see langword="null"/>.</param>
    /// <returns>The UTF-8 bytes of the JSON document, without frame header.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="envelope"/> is <see langword="null"/>.</exception>
    public static byte[] WriteEnvelope(IpcEnvelope envelope)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        return JsonSerializer.SerializeToUtf8Bytes(envelope, IpcJsonContext.Default.IpcEnvelope);
    }

    /// <summary>Reads an envelope from a frame body.</summary>
    /// <param name="body">The UTF-8 bytes of one JSON document.</param>
    /// <returns>The envelope, or <see langword="null"/> when the bytes are not a JSON object that can be read as an envelope. The envelope's own rules are checked separately with <see cref="IpcEnvelope.Validate"/>.</returns>
    public static IpcEnvelope? ReadEnvelope(ReadOnlySpan<byte> body)
    {
        try
        {
            return JsonSerializer.Deserialize(body, IpcJsonContext.Default.IpcEnvelope);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static JsonElement UnwrapEarlierForm(Type type, JsonElement payload)
    {
        string? member = type == typeof(DriveDraft) ? "draft" : type == typeof(AppSettings) ? "settings" : null;
        if (member is null || payload.ValueKind != JsonValueKind.Object)
        {
            return payload;
        }

        JsonElement inner = default;
        int count = 0;
        foreach (JsonProperty property in payload.EnumerateObject())
        {
            count++;
            if (count > 1)
            {
                return payload;
            }

            inner = property.Value;
            if (!string.Equals(property.Name, member, StringComparison.Ordinal) || inner.ValueKind != JsonValueKind.Object)
            {
                return payload;
            }
        }

        return count == 1 ? inner : payload;
    }

    private static JsonTypeInfo<T> GetTypeInfo<T>(IpcChannel channel) =>
        GetContext(channel).GetTypeInfo(typeof(T)) as JsonTypeInfo<T>
        ?? throw new NotSupportedException($"The type {typeof(T)} is not part of the {channel} channel's contract.");
}
