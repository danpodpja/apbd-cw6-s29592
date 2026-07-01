namespace apbd_cw6.Services;

public enum ServiceResultStatus
{
    Ok,
    NotFound,
    ValidationError,
    Conflict
}

public class ServiceResult<T>
{
    public ServiceResultStatus Status { get; }
    public string? Error { get; }
    public T? Value { get; }

    private ServiceResult(ServiceResultStatus status, T? value, string? error)
    {
        Status = status;
        Value = value;
        Error = error;
    }

    public static ServiceResult<T> Ok(T value) => new(ServiceResultStatus.Ok, value, null);
    public static ServiceResult<T> NotFound(string error) => new(ServiceResultStatus.NotFound, default, error);
    public static ServiceResult<T> Invalid(string error) => new(ServiceResultStatus.ValidationError, default, error);
    public static ServiceResult<T> Conflict(string error) => new(ServiceResultStatus.Conflict, default, error);
}
