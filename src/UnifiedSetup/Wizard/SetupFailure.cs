using System.ComponentModel;

namespace ClassroomSetupPreview;

internal sealed record SetupFailure(string Type, int HResult, int? WindowsError)
{
    internal static SetupFailure From(Exception error)
    {
        var reported = error;
        for (var cause = error; cause is not null; cause = cause.InnerException)
        {
            if (cause is StudentOperationFailed worker && worker.Failure is { } failure) return failure;
            var hresult = cause.HResult;
            if (cause is Win32Exception windows) return new(nameof(Win32Exception), hresult, windows.NativeErrorCode);
            if ((uint)hresult >> 16 == 0x8007) return new(cause.GetType().Name, hresult, hresult & 0xffff);
            reported = cause;
        }
        return new(reported.GetType().Name, reported.HResult, null);
    }
}

internal sealed class StudentOperationFailed(string error, SetupFailure? failure) : IOException(error)
{
    internal SetupFailure? Failure { get; } = failure;
}