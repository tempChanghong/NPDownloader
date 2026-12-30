using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;

namespace NPDownloader.App
{
    internal static class HostPipe
    {
        private const int MaxFrameLength = 65536;

        internal static async Task<string?> ReadRestoredVersionAsync(CancellationToken token)
        {
            // Setup can observe the process before the pipes are listening. Both
            // routes share the caller's eight-second deadline and bounded retries.
            bool readOnly = false;
            for (int i = 0; i < 4; i++)
            {
                try
                {
                    if (!readOnly)
                    {
                        try { return (await ExchangeAsync("software.update.status", null, token).ConfigureAwait(false)).RunningVersion; }
                        catch (UpdatePipeException error) when (error.Code == "HOST_ACCESS_DENIED")
                        { readOnly = true; }
                    }
                    return await ReadVersionProbeAsync(token).ConfigureAwait(false);
                }
                catch (UpdatePipeException error) when (i < 3 && error.Code is "HOST_UNAVAILABLE" or "HOST_RESPONSE_UNAVAILABLE")
                { await Task.Delay(500, token).ConfigureAwait(false); }
                catch (UpdatePipeException) { return null; }
            }
            return null;
        }

        internal static async Task<string?> ReadVersionFrameAsync(Stream pipe, CancellationToken token)
        {
            var size = new byte[1];
            await ReadExactAsync(pipe, size, token).ConfigureAwait(false);
            if (size[0] is 0 or > 128) return null;
            var data = new byte[size[0]];
            await ReadExactAsync(pipe, data, token).ConfigureAwait(false);
            string text = System.Text.Encoding.ASCII.GetString(data);
            return Version.TryParse(text, out var value) && value.Revision >= 0 && value.ToString(4) == text ? text : null;
        }

        private static async Task<string?> ReadVersionProbeAsync(CancellationToken token)
        {
            using var identity = WindowsIdentity.GetCurrent();
            using var process = Process.GetCurrentProcess();
            int session = process.SessionId;
            using var pipe = new NamedPipeClientStream(".", $"NPEduTools.v1.{identity.User!.Value}.{session}.running-version",
                PipeDirection.In, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
            using var interrupt = token.Register(pipe.Dispose);
            try
            {
                await pipe.ConnectAsync(1400, token).ConfigureAwait(false);
                using var peer = HostPipePeer.Authenticate(pipe.SafePipeHandle, session);
                return await ReadVersionFrameAsync(pipe, token).ConfigureAwait(false);
            }
            catch (Exception error) when (error is IOException or TimeoutException or ObjectDisposedException)
            {
                token.ThrowIfCancellationRequested();
                throw new UpdatePipeException("HOST_RESPONSE_UNAVAILABLE");
            }
            catch (UnauthorizedAccessException) { return null; }
        }

        internal static Task<HostUpdate> GetAsync(Guid? enrollment, CancellationToken cancellation) =>
            enrollment.HasValue ? ExchangeAsync("software.update.consent", enrollment, cancellation)
                : ReadStatusAsync(capability => ExchangeAsync(capability, null, cancellation));

        internal static async Task<HostUpdate> ReadStatusAsync(Func<string, Task<HostUpdate>> read)
        {
            try { return await read("software.update.status.details").ConfigureAwait(false); }
            catch (UpdatePipeException error) when (error.Code == "UnknownCapability") { }
            var status = await read("software.update.status").ConfigureAwait(false);
            if (status.State != "FAILED" || status.Reason is not ("ROLLED_BACK" or "ROLLBACK_SUCCEEDED"))
                return status;
            try { return await read("software.update.status.recovery").ConfigureAwait(false); }
            catch (UpdatePipeException error) when (error.Code == "UnknownCapability") { return status; }
        }

        private static async Task<HostUpdate> ExchangeAsync(string capability, Guid? enrollment, CancellationToken cancellation) =>
            (await ExchangeRawAsync(capability, enrollment, null, cancellation).ConfigureAwait(false)).Update
            ?? throw new UpdatePipeException("INVALID_RESPONSE");

        internal static async Task<HostUninstall> GetUninstallAsync(string? policyVersion, string? password, CancellationToken cancellation)
        {
            var input = policyVersion is null ? null : new HostUninstallInput { PolicyVersion = policyVersion, Password = password };
            var reply = await ExchangeRawAsync(input is null ? "software.uninstall.check" : "software.uninstall.authorize",
                null, input, cancellation).ConfigureAwait(false);
            return reply.Uninstall ?? throw new UpdatePipeException("INVALID_RESPONSE");
        }

        private static async Task<HostReply> ExchangeRawAsync(string capability, Guid? enrollment, HostUninstallInput? uninstall,
            CancellationToken cancellation)
        {
            using var identity = WindowsIdentity.GetCurrent();
            using var process = Process.GetCurrentProcess();
            int session = process.SessionId;
            using var pipe = new NamedPipeClientStream(".", $"NPEduTools.v1.{identity.User!.Value}.{session}",
                PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            deadline.CancelAfter(TimeSpan.FromSeconds(capability.StartsWith("software.uninstall.", StringComparison.Ordinal) ? 18 : 5));
            using var interrupt = deadline.Token.Register(pipe.Dispose);
            bool connected = false;
            try
            {
                await pipe.ConnectAsync(1400, deadline.Token).ConfigureAwait(false);
                connected = true;
                using var peer = HostPipePeer.Authenticate(pipe.SafePipeHandle, session);
                var request = new HostRequest
                {
                    Version = 1,
                    RequestId = Guid.NewGuid(),
                    Capability = capability,
                    Consent = enrollment is { } id ? new HostConsent { EnrollmentId = id, Accepted = true } : null,
                    Uninstall = uninstall
                };
                using var payload = new MemoryStream();
                try { new DataContractJsonSerializer(typeof(HostRequest)).WriteObject(payload, request); }
                finally { if (uninstall is not null) uninstall.Password = null; }
                var bytes = payload.ToArray();
                var length = BitConverter.GetBytes(bytes.Length);
                try
                {
                    await pipe.WriteAsync(length, 0, length.Length, deadline.Token).ConfigureAwait(false);
                    await pipe.WriteAsync(bytes, 0, bytes.Length, deadline.Token).ConfigureAwait(false);
                }
                finally
                {
                    if (uninstall is not null)
                    {
                        Array.Clear(bytes, 0, bytes.Length);
                        Array.Clear(payload.GetBuffer(), 0, checked((int)payload.Length));
                    }
                }
                await pipe.FlushAsync(deadline.Token).ConfigureAwait(false);
                await ReadExactAsync(pipe, length, deadline.Token).ConfigureAwait(false);
                int size = BitConverter.ToInt32(length, 0);
                if (size <= 0 || size > MaxFrameLength)
                    throw new InvalidDataException();

                var response = new byte[size];
                await ReadExactAsync(pipe, response, deadline.Token).ConfigureAwait(false);
                using var frame = new MemoryStream(response);
                var reply = (HostReply?)new DataContractJsonSerializer(typeof(HostReply)).ReadObject(frame);
                if (reply is null || reply.Version != 1 || reply.RequestId != request.RequestId)
                    throw new InvalidDataException();
                if (reply.Outcome == "Succeeded") return reply;
                throw new UpdatePipeException(reply.ErrorCode ?? "INVALID_RESPONSE");
            }
            catch (Exception ex) when (ex is TimeoutException or IOException or OperationCanceledException or ObjectDisposedException)
            {
                cancellation.ThrowIfCancellationRequested();
                throw new UpdatePipeException(connected ? "HOST_RESPONSE_UNAVAILABLE" : "HOST_UNAVAILABLE");
            }
            catch (Exception ex) when (ex is InvalidDataException or SerializationException or System.Xml.XmlException or FormatException)
            {
                throw new UpdatePipeException("INVALID_RESPONSE");
            }
            catch (UnauthorizedAccessException)
            {
                throw new UpdatePipeException("HOST_ACCESS_DENIED");
            }
        }

        private static async Task ReadExactAsync(Stream stream, byte[] target, CancellationToken token)
        {
            int offset = 0;
            while (offset < target.Length)
            {
                int count = await stream.ReadAsync(target, offset, target.Length - offset, token).ConfigureAwait(false);
                if (count == 0) throw new EndOfStreamException();
                offset += count;
            }
        }

        [DataContract]
        private sealed class HostRequest
        {
            [DataMember(Name = "version")] public int Version { get; set; }
            [DataMember(Name = "requestId")] public Guid RequestId { get; set; }
            [DataMember(Name = "capability")] public string? Capability { get; set; }
            [DataMember(Name = "softwareUpdateConsent", EmitDefaultValue = false)] public HostConsent? Consent { get; set; }
            [DataMember(Name = "uninstallInput", EmitDefaultValue = false)] public HostUninstallInput? Uninstall { get; set; }
        }

        [DataContract]
        private sealed class HostUninstallInput
        {
            [DataMember(Name = "policyVersion")] public string? PolicyVersion { get; set; }
            [DataMember(Name = "password")] public string? Password { get; set; }
        }

        [DataContract]
        private sealed class HostConsent
        {
            [DataMember(Name = "enrollmentId")] public Guid EnrollmentId { get; set; }
            [DataMember(Name = "accepted")] public bool Accepted { get; set; }
        }

        [DataContract]
        private sealed class HostReply
        {
            [DataMember(Name = "version")] public int Version { get; set; }
            [DataMember(Name = "requestId")] public Guid RequestId { get; set; }
            [DataMember(Name = "outcome")] public string? Outcome { get; set; }
            [DataMember(Name = "errorCode")] public string? ErrorCode { get; set; }
            [DataMember(Name = "softwareUpdate")] public HostUpdate? Update { get; set; }
            [DataMember(Name = "uninstallStatus")] public HostUninstall? Uninstall { get; set; }
        }
    }

    [DataContract]
    internal sealed class HostUninstall
    {
        [DataMember(Name = "state")] public string? State { get; set; }
        [DataMember(Name = "target")] public string? Target { get; set; }
        [DataMember(Name = "factor")] public string? Factor { get; set; }
        [DataMember(Name = "policyVersion")] public string? PolicyVersion { get; set; }
        [DataMember(Name = "attempt")] public Guid? Attempt { get; set; }
    }

    internal sealed class UpdatePipeException(string code) : Exception
    {
        internal string Code { get; } = code;
    }

    [DataContract]
    internal sealed class HostUpdate
    {
        [DataMember(Name = "enrollment")] public string? Enrollment { get; set; }
        [DataMember(Name = "enrollmentId")] public Guid? EnrollmentId { get; set; }
        [DataMember(Name = "localConsent")] public bool LocalConsent { get; set; }
        [DataMember(Name = "runningVersion")] public string? RunningVersion { get; set; }
        [DataMember(Name = "schoolName")] public string? SchoolName { get; set; }
        [DataMember(Name = "className")] public string? ClassName { get; set; }
        [DataMember(Name = "deviceName")] public string? DeviceName { get; set; }
        [DataMember(Name = "state")] public string? State { get; set; }
        [DataMember(Name = "reason")] public string? Reason { get; set; }
        [DataMember(Name = "targetVersion")] public string? TargetVersion { get; set; }
        [DataMember(Name = "previousVersion")] public string? PreviousVersion { get; set; }
        [DataMember(Name = "rollbackConfirmed")] public bool RollbackConfirmed { get; set; }
        [DataMember(Name = "planId")] public Guid? PlanId { get; set; }
        [DataMember(Name = "maintenanceReceipt")] public HostMaintenanceReceipt? MaintenanceReceipt { get; set; }
    }

    [DataContract]
    internal sealed class HostMaintenanceReceipt
    {
        [DataMember(Name = "planId")] public Guid PlanId { get; set; }
        [DataMember(Name = "deviceId")] public string? DeviceId { get; set; }
        [DataMember(Name = "schoolName")] public string? SchoolName { get; set; }
        [DataMember(Name = "className")] public string? ClassName { get; set; }
        [DataMember(Name = "deviceName")] public string? DeviceName { get; set; }
        [DataMember(Name = "state")] public string? State { get; set; }
        [DataMember(Name = "reason")] public string? Reason { get; set; }
        [DataMember(Name = "previousVersion")] public string? PreviousVersion { get; set; }
        [DataMember(Name = "targetVersion")] public string? TargetVersion { get; set; }
        [DataMember(Name = "runningVersion")] public string? RunningVersion { get; set; }
        [DataMember(Name = "updatedAt")] public string? UpdatedAt { get; set; }
        [DataMember(Name = "observedAt")] public string? ObservedAt { get; set; }
        [DataMember(Name = "rollbackConfirmedAt")] public string? RollbackConfirmedAt { get; set; }
        [DataMember(Name = "isHistorical")] public bool IsHistorical { get; set; }
    }
}
