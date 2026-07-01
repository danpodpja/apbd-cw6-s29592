using System.Data;
using apbd_cw6.DTOs;
using Microsoft.Data.SqlClient;

namespace apbd_cw6.Services;

public class AppointmentService
{
    private static readonly string[] AllowedStatuses = { "Scheduled", "Completed", "Cancelled" };

    private readonly string _connectionString;

    public AppointmentService(IConfiguration configuration)
    {
        _connectionString = configuration.GetConnectionString("DefaultConnection")
            ?? throw new InvalidOperationException("Connection string 'DefaultConnection' is missing.");
    }

    public async Task<List<AppointmentListDto>> GetAppointmentsAsync(string? status, string? patientLastName)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();

        await using var command = new SqlCommand("""
            SELECT
                a.IdAppointment,
                a.AppointmentDate,
                a.Status,
                a.Reason,
                p.FirstName + N' ' + p.LastName AS PatientFullName,
                p.Email AS PatientEmail
            FROM dbo.Appointments a
            JOIN dbo.Patients p ON p.IdPatient = a.IdPatient
            WHERE (@Status IS NULL OR a.Status = @Status)
              AND (@PatientLastName IS NULL OR p.LastName = @PatientLastName)
            ORDER BY a.AppointmentDate;
            """, connection);

        command.Parameters.Add("@Status", SqlDbType.NVarChar, 30).Value = (object?)status ?? DBNull.Value;
        command.Parameters.Add("@PatientLastName", SqlDbType.NVarChar, 80).Value = (object?)patientLastName ?? DBNull.Value;

        var result = new List<AppointmentListDto>();

        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            result.Add(new AppointmentListDto
            {
                IdAppointment = reader.GetInt32(reader.GetOrdinal("IdAppointment")),
                AppointmentDate = reader.GetDateTime(reader.GetOrdinal("AppointmentDate")),
                Status = reader.GetString(reader.GetOrdinal("Status")),
                Reason = reader.GetString(reader.GetOrdinal("Reason")),
                PatientFullName = reader.GetString(reader.GetOrdinal("PatientFullName")),
                PatientEmail = reader.GetString(reader.GetOrdinal("PatientEmail"))
            });
        }

        return result;
    }

    public async Task<AppointmentDetailsDto?> GetAppointmentDetailsAsync(int idAppointment)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();

        return await GetAppointmentDetailsAsync(connection, idAppointment, transaction: null);
    }

    public async Task<ServiceResult<AppointmentDetailsDto>> CreateAppointmentAsync(CreateAppointmentRequestDto request)
    {
        if (string.IsNullOrWhiteSpace(request.Reason) || request.Reason.Length > 250)
        {
            return ServiceResult<AppointmentDetailsDto>.Invalid("Reason must not be empty and must be at most 250 characters.");
        }

        if (request.AppointmentDate < DateTime.Now)
        {
            return ServiceResult<AppointmentDetailsDto>.Invalid("Appointment date cannot be in the past.");
        }

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();

        if (!await IsPatientActiveAsync(connection, transaction, request.IdPatient))
        {
            await transaction.RollbackAsync();
            return ServiceResult<AppointmentDetailsDto>.Invalid("Patient does not exist or is not active.");
        }

        if (!await IsDoctorActiveAsync(connection, transaction, request.IdDoctor))
        {
            await transaction.RollbackAsync();
            return ServiceResult<AppointmentDetailsDto>.Invalid("Doctor does not exist or is not active.");
        }

        if (await HasDoctorConflictAsync(connection, transaction, request.IdDoctor, request.AppointmentDate, excludeIdAppointment: null))
        {
            await transaction.RollbackAsync();
            return ServiceResult<AppointmentDetailsDto>.Conflict("Doctor already has an appointment at this date and time.");
        }

        await using var insertCommand = new SqlCommand("""
            INSERT INTO dbo.Appointments (IdPatient, IdDoctor, AppointmentDate, Status, Reason, InternalNotes)
            OUTPUT INSERTED.IdAppointment
            VALUES (@IdPatient, @IdDoctor, @AppointmentDate, @Status, @Reason, NULL);
            """, connection, transaction);

        insertCommand.Parameters.Add("@IdPatient", SqlDbType.Int).Value = request.IdPatient;
        insertCommand.Parameters.Add("@IdDoctor", SqlDbType.Int).Value = request.IdDoctor;
        insertCommand.Parameters.Add("@AppointmentDate", SqlDbType.DateTime2).Value = request.AppointmentDate;
        insertCommand.Parameters.Add("@Status", SqlDbType.NVarChar, 30).Value = "Scheduled";
        insertCommand.Parameters.Add("@Reason", SqlDbType.NVarChar, 250).Value = request.Reason;

        var newId = (int)(await insertCommand.ExecuteScalarAsync())!;

        var details = await GetAppointmentDetailsAsync(connection, newId, transaction);

        await transaction.CommitAsync();

        return ServiceResult<AppointmentDetailsDto>.Ok(details!);
    }

    public async Task<ServiceResult<AppointmentDetailsDto>> UpdateAppointmentAsync(int idAppointment, UpdateAppointmentRequestDto request)
    {
        if (!AllowedStatuses.Contains(request.Status))
        {
            return ServiceResult<AppointmentDetailsDto>.Invalid($"Status must be one of: {string.Join(", ", AllowedStatuses)}.");
        }

        if (string.IsNullOrWhiteSpace(request.Reason) || request.Reason.Length > 250)
        {
            return ServiceResult<AppointmentDetailsDto>.Invalid("Reason must not be empty and must be at most 250 characters.");
        }

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();

        var current = await GetAppointmentCoreAsync(connection, transaction, idAppointment);
        if (current is null)
        {
            await transaction.RollbackAsync();
            return ServiceResult<AppointmentDetailsDto>.NotFound("Appointment not found.");
        }

        if (!await IsPatientActiveAsync(connection, transaction, request.IdPatient))
        {
            await transaction.RollbackAsync();
            return ServiceResult<AppointmentDetailsDto>.Invalid("Patient does not exist or is not active.");
        }

        if (!await IsDoctorActiveAsync(connection, transaction, request.IdDoctor))
        {
            await transaction.RollbackAsync();
            return ServiceResult<AppointmentDetailsDto>.Invalid("Doctor does not exist or is not active.");
        }

        var (currentStatus, currentDate) = current.Value;
        var dateChanged = currentDate != request.AppointmentDate;

        if (currentStatus == "Completed" && dateChanged)
        {
            await transaction.RollbackAsync();
            return ServiceResult<AppointmentDetailsDto>.Conflict("Cannot change the date of a completed appointment.");
        }

        if (dateChanged && await HasDoctorConflictAsync(connection, transaction, request.IdDoctor, request.AppointmentDate, idAppointment))
        {
            await transaction.RollbackAsync();
            return ServiceResult<AppointmentDetailsDto>.Conflict("Doctor already has an appointment at this date and time.");
        }

        await using var updateCommand = new SqlCommand("""
            UPDATE dbo.Appointments
            SET IdPatient = @IdPatient,
                IdDoctor = @IdDoctor,
                AppointmentDate = @AppointmentDate,
                Status = @Status,
                Reason = @Reason,
                InternalNotes = @InternalNotes
            WHERE IdAppointment = @IdAppointment;
            """, connection, transaction);

        updateCommand.Parameters.Add("@IdPatient", SqlDbType.Int).Value = request.IdPatient;
        updateCommand.Parameters.Add("@IdDoctor", SqlDbType.Int).Value = request.IdDoctor;
        updateCommand.Parameters.Add("@AppointmentDate", SqlDbType.DateTime2).Value = request.AppointmentDate;
        updateCommand.Parameters.Add("@Status", SqlDbType.NVarChar, 30).Value = request.Status;
        updateCommand.Parameters.Add("@Reason", SqlDbType.NVarChar, 250).Value = request.Reason;
        updateCommand.Parameters.Add("@InternalNotes", SqlDbType.NVarChar, 500).Value = (object?)request.InternalNotes ?? DBNull.Value;
        updateCommand.Parameters.Add("@IdAppointment", SqlDbType.Int).Value = idAppointment;

        await updateCommand.ExecuteNonQueryAsync();

        var details = await GetAppointmentDetailsAsync(connection, idAppointment, transaction);

        await transaction.CommitAsync();

        return ServiceResult<AppointmentDetailsDto>.Ok(details!);
    }

    public async Task<ServiceResult<bool>> DeleteAppointmentAsync(int idAppointment)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();

        var current = await GetAppointmentCoreAsync(connection, transaction, idAppointment);
        if (current is null)
        {
            await transaction.RollbackAsync();
            return ServiceResult<bool>.NotFound("Appointment not found.");
        }

        if (current.Value.Status == "Completed")
        {
            await transaction.RollbackAsync();
            return ServiceResult<bool>.Conflict("Completed appointments cannot be deleted.");
        }

        await using var deleteCommand = new SqlCommand(
            "DELETE FROM dbo.Appointments WHERE IdAppointment = @IdAppointment;",
            connection, transaction);
        deleteCommand.Parameters.Add("@IdAppointment", SqlDbType.Int).Value = idAppointment;

        await deleteCommand.ExecuteNonQueryAsync();
        await transaction.CommitAsync();

        return ServiceResult<bool>.Ok(true);
    }

    private static async Task<(string Status, DateTime AppointmentDate)?> GetAppointmentCoreAsync(
        SqlConnection connection, SqlTransaction transaction, int idAppointment)
    {
        await using var command = new SqlCommand(
            "SELECT Status, AppointmentDate FROM dbo.Appointments WHERE IdAppointment = @IdAppointment;",
            connection, transaction);
        command.Parameters.Add("@IdAppointment", SqlDbType.Int).Value = idAppointment;

        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
        {
            return null;
        }

        return (reader.GetString(0), reader.GetDateTime(1));
    }

    private static async Task<AppointmentDetailsDto?> GetAppointmentDetailsAsync(
        SqlConnection connection, int idAppointment, SqlTransaction? transaction)
    {
        await using var command = new SqlCommand("""
            SELECT
                a.IdAppointment,
                a.AppointmentDate,
                a.Status,
                a.Reason,
                a.InternalNotes,
                a.CreatedAt,
                p.IdPatient,
                p.FirstName + N' ' + p.LastName AS PatientFullName,
                p.Email AS PatientEmail,
                p.PhoneNumber AS PatientPhoneNumber,
                d.IdDoctor,
                d.FirstName + N' ' + d.LastName AS DoctorFullName,
                d.LicenseNumber AS DoctorLicenseNumber,
                s.Name AS SpecializationName
            FROM dbo.Appointments a
            JOIN dbo.Patients p ON p.IdPatient = a.IdPatient
            JOIN dbo.Doctors d ON d.IdDoctor = a.IdDoctor
            JOIN dbo.Specializations s ON s.IdSpecialization = d.IdSpecialization
            WHERE a.IdAppointment = @IdAppointment;
            """, connection, transaction);

        command.Parameters.Add("@IdAppointment", SqlDbType.Int).Value = idAppointment;

        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
        {
            return null;
        }

        return new AppointmentDetailsDto
        {
            IdAppointment = reader.GetInt32(reader.GetOrdinal("IdAppointment")),
            AppointmentDate = reader.GetDateTime(reader.GetOrdinal("AppointmentDate")),
            Status = reader.GetString(reader.GetOrdinal("Status")),
            Reason = reader.GetString(reader.GetOrdinal("Reason")),
            InternalNotes = reader.IsDBNull(reader.GetOrdinal("InternalNotes")) ? null : reader.GetString(reader.GetOrdinal("InternalNotes")),
            CreatedAt = reader.GetDateTime(reader.GetOrdinal("CreatedAt")),
            IdPatient = reader.GetInt32(reader.GetOrdinal("IdPatient")),
            PatientFullName = reader.GetString(reader.GetOrdinal("PatientFullName")),
            PatientEmail = reader.GetString(reader.GetOrdinal("PatientEmail")),
            PatientPhoneNumber = reader.GetString(reader.GetOrdinal("PatientPhoneNumber")),
            IdDoctor = reader.GetInt32(reader.GetOrdinal("IdDoctor")),
            DoctorFullName = reader.GetString(reader.GetOrdinal("DoctorFullName")),
            DoctorLicenseNumber = reader.GetString(reader.GetOrdinal("DoctorLicenseNumber")),
            SpecializationName = reader.GetString(reader.GetOrdinal("SpecializationName"))
        };
    }

    private static async Task<bool> IsPatientActiveAsync(SqlConnection connection, SqlTransaction transaction, int idPatient)
    {
        await using var command = new SqlCommand(
            "SELECT IsActive FROM dbo.Patients WHERE IdPatient = @IdPatient;",
            connection, transaction);
        command.Parameters.Add("@IdPatient", SqlDbType.Int).Value = idPatient;

        var result = await command.ExecuteScalarAsync();
        return result is bool isActive && isActive;
    }

    private static async Task<bool> IsDoctorActiveAsync(SqlConnection connection, SqlTransaction transaction, int idDoctor)
    {
        await using var command = new SqlCommand(
            "SELECT IsActive FROM dbo.Doctors WHERE IdDoctor = @IdDoctor;",
            connection, transaction);
        command.Parameters.Add("@IdDoctor", SqlDbType.Int).Value = idDoctor;

        var result = await command.ExecuteScalarAsync();
        return result is bool isActive && isActive;
    }

    private static async Task<bool> HasDoctorConflictAsync(
        SqlConnection connection, SqlTransaction transaction, int idDoctor, DateTime appointmentDate, int? excludeIdAppointment)
    {
        await using var command = new SqlCommand("""
            SELECT COUNT(1)
            FROM dbo.Appointments
            WHERE IdDoctor = @IdDoctor
              AND AppointmentDate = @AppointmentDate
              AND (@ExcludeIdAppointment IS NULL OR IdAppointment <> @ExcludeIdAppointment);
            """, connection, transaction);

        command.Parameters.Add("@IdDoctor", SqlDbType.Int).Value = idDoctor;
        command.Parameters.Add("@AppointmentDate", SqlDbType.DateTime2).Value = appointmentDate;
        command.Parameters.Add("@ExcludeIdAppointment", SqlDbType.Int).Value = (object?)excludeIdAppointment ?? DBNull.Value;

        var count = (int)(await command.ExecuteScalarAsync())!;
        return count > 0;
    }
}
