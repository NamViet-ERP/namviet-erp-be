namespace NamViet.ERP.Api.Application.Dtos.Hr;

public record DepartmentChildDto(
    int Id,
    string Code,
    string Name,
    bool IsActive,
    int EmployeeCount,
    int UserCount = 0);

public record DepartmentDto(
    int Id,
    string Code,
    string Name,
    int? ParentId,
    string? Block,
    bool IsActive,
    int EmployeeCount,
    IReadOnlyList<DepartmentChildDto> Children,
    int UserCount = 0);

public record DepartmentMemberDto(
    int Id,
    string Code,
    string FullName,
    string? Email,
    string? Phone,
    string Status,
    string? PositionName);

public record DepartmentUserDto(
    Guid Id,
    string EmployeeCode,
    string Name,
    string? Email,
    string Role,
    bool IsActive);
