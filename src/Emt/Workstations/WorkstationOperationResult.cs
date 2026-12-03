using FSDEV.MOD.Emt.Emt.Validation;

namespace FSDEV.MOD.Emt.Emt.Workstations;

/// <summary>
/// Result of a workstation operation: a value, or a Reason (07 §3.3) with optional ValidationErrors and ConflictByName.
/// Unlike the EMT OperationResult a Reason other than ValidationFailed can carry field errors (CodeExists → WORKSTATION_CODE_EXISTS).
/// </summary>
public sealed class WorkstationOperationResult<T>
{
    public bool Successful => Reason is null;
    public string? Reason { get; private init; }
    public T? Value { get; private init; }
    public IReadOnlyList<ValidationError> ValidationErrors { get; private init; } = [];
    public string? ConflictByName { get; private init; }

    /// <summary>Set with <see cref="UserAlreadyAssigned"/> only: code and name ('' when none) of the workstation the user is assigned to.</summary>
    public string? AssignedWorkstationCode { get; private init; }
    public string? AssignedWorkstationName { get; private init; }

    public static WorkstationOperationResult<T> Ok(T value) => new() { Value = value };

    public static WorkstationOperationResult<T> Fail(string reason, params ValidationError[] errors) => new() { Reason = reason, ValidationErrors = errors };

    public static WorkstationOperationResult<T> Invalid(IReadOnlyList<ValidationError> errors) => new() { Reason = WorkstationConstants.Reasons.VALIDATION_FAILED, ValidationErrors = errors };

    public static WorkstationOperationResult<T> Conflicted(string byName) => new() { Reason = WorkstationConstants.Reasons.CONFLICT, ConflictByName = byName };

    /// <summary>BR-02: the user is already the current user of the workstation with this code and name.</summary>
    public static WorkstationOperationResult<T> UserAlreadyAssigned(string code, string name) => new()
    {
        Reason = WorkstationConstants.Reasons.VALIDATION_FAILED,
        ValidationErrors = [new ValidationError(WorkstationConstants.Fields.CURRENT_USER_ID, WorkstationConstants.MessageKeys.USER_ALREADY_ASSIGNED)],
        AssignedWorkstationCode = code,
        AssignedWorkstationName = name,
    };
}
