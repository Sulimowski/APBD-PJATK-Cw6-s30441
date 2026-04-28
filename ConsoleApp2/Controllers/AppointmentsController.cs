using System.Data;
using ConsoleApp2.DTOs;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;

namespace ConsoleApp2.Controllers;

[ApiController]
[Route("api/[controller]")]
public class AppointmentsController(IConfiguration configuration) : ControllerBase
{
    private static readonly HashSet<string> AllowedStatuses = ["Scheduled", "Completed", "Cancelled"];
    private readonly string _connectionString = configuration.GetConnectionString("DefaultConnection")
                                                 ?? throw new InvalidOperationException("Missing DefaultConnection.");

    [HttpGet]
    [ProducesResponseType(typeof(List<AppointmentListDto>), StatusCodes.Status200OK)]
    public async Task<ActionResult<IEnumerable<AppointmentListDto>>> GetAppointments(
        [FromQuery] string? status,
        [FromQuery] string? patientLastName)
    {
        if (!string.IsNullOrWhiteSpace(status) && !AllowedStatuses.Contains(status))
        {
            return BadRequest(new ErrorResponseDto { Message = "Status must be Scheduled, Completed or Cancelled." });
        }

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();

        const string sql = """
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
                           """;

        await using var command = new SqlCommand(sql, connection);
        command.Parameters.Add("@Status", SqlDbType.NVarChar, 30).Value =
            string.IsNullOrWhiteSpace(status) ? DBNull.Value : status;
        command.Parameters.Add("@PatientLastName", SqlDbType.NVarChar, 80).Value =
            string.IsNullOrWhiteSpace(patientLastName) ? DBNull.Value : patientLastName;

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

        return Ok(result);
    }

    [HttpGet("{idAppointment:int}")]
    [ProducesResponseType(typeof(AppointmentDetailsDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ErrorResponseDto), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<AppointmentDetailsDto>> GetAppointmentById(int idAppointment)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();

        const string sql = """
                           SELECT
                               a.IdAppointment,
                               a.IdPatient,
                               a.IdDoctor,
                               a.AppointmentDate,
                               a.Status,
                               a.Reason,
                               a.InternalNotes,
                               a.CreatedAt,
                               p.FirstName + N' ' + p.LastName AS PatientFullName,
                               p.Email AS PatientEmail,
                               p.PhoneNumber AS PatientPhoneNumber,
                               d.FirstName + N' ' + d.LastName AS DoctorFullName,
                               d.LicenseNumber AS DoctorLicenseNumber,
                               s.Name AS SpecializationName
                           FROM dbo.Appointments a
                           JOIN dbo.Patients p ON p.IdPatient = a.IdPatient
                           JOIN dbo.Doctors d ON d.IdDoctor = a.IdDoctor
                           JOIN dbo.Specializations s ON s.IdSpecialization = d.IdSpecialization
                           WHERE a.IdAppointment = @IdAppointment;
                           """;

        await using var command = new SqlCommand(sql, connection);
        command.Parameters.Add("@IdAppointment", SqlDbType.Int).Value = idAppointment;

        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
        {
            return NotFound(new ErrorResponseDto { Message = "Appointment not found." });
        }

        var dto = new AppointmentDetailsDto
        {
            IdAppointment = reader.GetInt32(reader.GetOrdinal("IdAppointment")),
            IdPatient = reader.GetInt32(reader.GetOrdinal("IdPatient")),
            IdDoctor = reader.GetInt32(reader.GetOrdinal("IdDoctor")),
            AppointmentDate = reader.GetDateTime(reader.GetOrdinal("AppointmentDate")),
            Status = reader.GetString(reader.GetOrdinal("Status")),
            Reason = reader.GetString(reader.GetOrdinal("Reason")),
            InternalNotes = reader.IsDBNull(reader.GetOrdinal("InternalNotes"))
                ? null
                : reader.GetString(reader.GetOrdinal("InternalNotes")),
            CreatedAt = reader.GetDateTime(reader.GetOrdinal("CreatedAt")),
            PatientFullName = reader.GetString(reader.GetOrdinal("PatientFullName")),
            PatientEmail = reader.GetString(reader.GetOrdinal("PatientEmail")),
            PatientPhoneNumber = reader.GetString(reader.GetOrdinal("PatientPhoneNumber")),
            DoctorFullName = reader.GetString(reader.GetOrdinal("DoctorFullName")),
            DoctorLicenseNumber = reader.GetString(reader.GetOrdinal("DoctorLicenseNumber")),
            SpecializationName = reader.GetString(reader.GetOrdinal("SpecializationName"))
        };

        return Ok(dto);
    }

    [HttpPost]
    [ProducesResponseType(typeof(AppointmentDetailsDto), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ErrorResponseDto), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ErrorResponseDto), StatusCodes.Status409Conflict)]
    public async Task<ActionResult<AppointmentDetailsDto>> CreateAppointment([FromBody] CreateAppointmentRequestDto request)
    {
        var badRequest = ValidateCreateOrUpdateRequest(request.IdPatient, request.IdDoctor, request.AppointmentDate, request.Reason);
        if (badRequest is not null)
        {
            return badRequest;
        }

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();

        if (!await IsActivePatientAsync(connection, request.IdPatient))
        {
            return BadRequest(new ErrorResponseDto { Message = "Patient does not exist or is inactive." });
        }

        if (!await IsActiveDoctorAsync(connection, request.IdDoctor))
        {
            return BadRequest(new ErrorResponseDto { Message = "Doctor does not exist or is inactive." });
        }

        if (await HasScheduleConflictAsync(connection, request.IdDoctor, request.AppointmentDate, null))
        {
            return Conflict(new ErrorResponseDto { Message = "Doctor already has a scheduled appointment at this time." });
        }

        const string insertSql = """
                                 INSERT INTO dbo.Appointments (IdPatient, IdDoctor, AppointmentDate, Status, Reason, InternalNotes)
                                 OUTPUT INSERTED.IdAppointment
                                 VALUES (@IdPatient, @IdDoctor, @AppointmentDate, @Status, @Reason, @InternalNotes);
                                 """;

        await using var command = new SqlCommand(insertSql, connection);
        command.Parameters.Add("@IdPatient", SqlDbType.Int).Value = request.IdPatient;
        command.Parameters.Add("@IdDoctor", SqlDbType.Int).Value = request.IdDoctor;
        command.Parameters.Add("@AppointmentDate", SqlDbType.DateTime2).Value = request.AppointmentDate;
        command.Parameters.Add("@Status", SqlDbType.NVarChar, 30).Value = "Scheduled";
        command.Parameters.Add("@Reason", SqlDbType.NVarChar, 250).Value = request.Reason.Trim();
        command.Parameters.Add("@InternalNotes", SqlDbType.NVarChar, 500).Value = DBNull.Value;

        var createdId = (int)(await command.ExecuteScalarAsync() ?? 0);

        return CreatedAtAction(nameof(GetAppointmentById), new { idAppointment = createdId }, await GetAppointmentDetailsAsync(connection, createdId));
    }

    [HttpPut("{idAppointment:int}")]
    [ProducesResponseType(typeof(AppointmentDetailsDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ErrorResponseDto), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ErrorResponseDto), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ErrorResponseDto), StatusCodes.Status409Conflict)]
    public async Task<ActionResult<AppointmentDetailsDto>> UpdateAppointment(int idAppointment, [FromBody] UpdateAppointmentRequestDto request)
    {
        var badRequest = ValidateCreateOrUpdateRequest(request.IdPatient, request.IdDoctor, request.AppointmentDate, request.Reason);
        if (badRequest is not null)
        {
            return badRequest;
        }

        if (!AllowedStatuses.Contains(request.Status))
        {
            return BadRequest(new ErrorResponseDto { Message = "Status must be Scheduled, Completed or Cancelled." });
        }

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();

        var currentAppointment = await GetCurrentAppointmentMetadataAsync(connection, idAppointment);
        if (currentAppointment is null)
        {
            return NotFound(new ErrorResponseDto { Message = "Appointment not found." });
        }

        var currentAppointmentValue = currentAppointment.Value;
        if (currentAppointmentValue.Status == "Completed" &&
            currentAppointmentValue.AppointmentDate != request.AppointmentDate)
        {
            return Conflict(new ErrorResponseDto { Message = "Cannot change date of a completed appointment." });
        }

        if (!await IsActivePatientAsync(connection, request.IdPatient))
        {
            return BadRequest(new ErrorResponseDto { Message = "Patient does not exist or is inactive." });
        }

        if (!await IsActiveDoctorAsync(connection, request.IdDoctor))
        {
            return BadRequest(new ErrorResponseDto { Message = "Doctor does not exist or is inactive." });
        }

        if (await HasScheduleConflictAsync(connection, request.IdDoctor, request.AppointmentDate, idAppointment))
        {
            return Conflict(new ErrorResponseDto { Message = "Doctor already has a scheduled appointment at this time." });
        }

        const string updateSql = """
                                 UPDATE dbo.Appointments
                                 SET IdPatient = @IdPatient,
                                     IdDoctor = @IdDoctor,
                                     AppointmentDate = @AppointmentDate,
                                     Status = @Status,
                                     Reason = @Reason,
                                     InternalNotes = @InternalNotes
                                 WHERE IdAppointment = @IdAppointment;
                                 """;

        await using var command = new SqlCommand(updateSql, connection);
        command.Parameters.Add("@IdPatient", SqlDbType.Int).Value = request.IdPatient;
        command.Parameters.Add("@IdDoctor", SqlDbType.Int).Value = request.IdDoctor;
        command.Parameters.Add("@AppointmentDate", SqlDbType.DateTime2).Value = request.AppointmentDate;
        command.Parameters.Add("@Status", SqlDbType.NVarChar, 30).Value = request.Status;
        command.Parameters.Add("@Reason", SqlDbType.NVarChar, 250).Value = request.Reason.Trim();
        command.Parameters.Add("@InternalNotes", SqlDbType.NVarChar, 500).Value =
            string.IsNullOrWhiteSpace(request.InternalNotes) ? DBNull.Value : request.InternalNotes.Trim();
        command.Parameters.Add("@IdAppointment", SqlDbType.Int).Value = idAppointment;

        await command.ExecuteNonQueryAsync();

        return Ok(await GetAppointmentDetailsAsync(connection, idAppointment));
    }

    [HttpDelete("{idAppointment:int}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ErrorResponseDto), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ErrorResponseDto), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> DeleteAppointment(int idAppointment)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();

        var currentAppointment = await GetCurrentAppointmentMetadataAsync(connection, idAppointment);
        if (currentAppointment is null)
        {
            return NotFound(new ErrorResponseDto { Message = "Appointment not found." });
        }

        if (currentAppointment.Value.Status == "Completed")
        {
            return Conflict(new ErrorResponseDto { Message = "Completed appointment cannot be deleted." });
        }

        const string deleteSql = """
                                 DELETE FROM dbo.Appointments
                                 WHERE IdAppointment = @IdAppointment;
                                 """;

        await using var command = new SqlCommand(deleteSql, connection);
        command.Parameters.Add("@IdAppointment", SqlDbType.Int).Value = idAppointment;
        await command.ExecuteNonQueryAsync();

        return NoContent();
    }

    private ActionResult? ValidateCreateOrUpdateRequest(int idPatient, int idDoctor, DateTime appointmentDate, string reason)
    {
        if (idPatient <= 0 || idDoctor <= 0)
        {
            return BadRequest(new ErrorResponseDto { Message = "IdPatient and IdDoctor must be positive numbers." });
        }

        if (appointmentDate <= DateTime.UtcNow)
        {
            return BadRequest(new ErrorResponseDto { Message = "Appointment date must be in the future." });
        }

        if (string.IsNullOrWhiteSpace(reason))
        {
            return BadRequest(new ErrorResponseDto { Message = "Reason cannot be empty." });
        }

        if (reason.Trim().Length > 250)
        {
            return BadRequest(new ErrorResponseDto { Message = "Reason cannot exceed 250 characters." });
        }

        return null;
    }

    private async Task<bool> IsActivePatientAsync(SqlConnection connection, int idPatient)
    {
        const string sql = """
                           SELECT COUNT(1)
                           FROM dbo.Patients
                           WHERE IdPatient = @IdPatient AND IsActive = 1;
                           """;

        await using var command = new SqlCommand(sql, connection);
        command.Parameters.Add("@IdPatient", SqlDbType.Int).Value = idPatient;

        var count = (int)(await command.ExecuteScalarAsync() ?? 0);
        return count > 0;
    }

    private async Task<bool> IsActiveDoctorAsync(SqlConnection connection, int idDoctor)
    {
        const string sql = """
                           SELECT COUNT(1)
                           FROM dbo.Doctors
                           WHERE IdDoctor = @IdDoctor AND IsActive = 1;
                           """;

        await using var command = new SqlCommand(sql, connection);
        command.Parameters.Add("@IdDoctor", SqlDbType.Int).Value = idDoctor;

        var count = (int)(await command.ExecuteScalarAsync() ?? 0);
        return count > 0;
    }

    private async Task<bool> HasScheduleConflictAsync(SqlConnection connection, int idDoctor, DateTime appointmentDate, int? excludedAppointmentId)
    {
        const string sql = """
                           SELECT COUNT(1)
                           FROM dbo.Appointments
                           WHERE IdDoctor = @IdDoctor
                             AND AppointmentDate = @AppointmentDate
                             AND Status = N'Scheduled'
                             AND (@ExcludedId IS NULL OR IdAppointment <> @ExcludedId);
                           """;

        await using var command = new SqlCommand(sql, connection);
        command.Parameters.Add("@IdDoctor", SqlDbType.Int).Value = idDoctor;
        command.Parameters.Add("@AppointmentDate", SqlDbType.DateTime2).Value = appointmentDate;
        command.Parameters.Add("@ExcludedId", SqlDbType.Int).Value = excludedAppointmentId.HasValue
            ? excludedAppointmentId.Value
            : DBNull.Value;

        var count = (int)(await command.ExecuteScalarAsync() ?? 0);
        return count > 0;
    }

    private async Task<(DateTime AppointmentDate, string Status)?> GetCurrentAppointmentMetadataAsync(SqlConnection connection, int idAppointment)
    {
        const string sql = """
                           SELECT AppointmentDate, Status
                           FROM dbo.Appointments
                           WHERE IdAppointment = @IdAppointment;
                           """;

        await using var command = new SqlCommand(sql, connection);
        command.Parameters.Add("@IdAppointment", SqlDbType.Int).Value = idAppointment;

        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
        {
            return null;
        }

        return (
            reader.GetDateTime(reader.GetOrdinal("AppointmentDate")),
            reader.GetString(reader.GetOrdinal("Status"))
        );
    }

    private async Task<AppointmentDetailsDto> GetAppointmentDetailsAsync(SqlConnection connection, int idAppointment)
    {
        const string sql = """
                           SELECT
                               a.IdAppointment,
                               a.IdPatient,
                               a.IdDoctor,
                               a.AppointmentDate,
                               a.Status,
                               a.Reason,
                               a.InternalNotes,
                               a.CreatedAt,
                               p.FirstName + N' ' + p.LastName AS PatientFullName,
                               p.Email AS PatientEmail,
                               p.PhoneNumber AS PatientPhoneNumber,
                               d.FirstName + N' ' + d.LastName AS DoctorFullName,
                               d.LicenseNumber AS DoctorLicenseNumber,
                               s.Name AS SpecializationName
                           FROM dbo.Appointments a
                           JOIN dbo.Patients p ON p.IdPatient = a.IdPatient
                           JOIN dbo.Doctors d ON d.IdDoctor = a.IdDoctor
                           JOIN dbo.Specializations s ON s.IdSpecialization = d.IdSpecialization
                           WHERE a.IdAppointment = @IdAppointment;
                           """;

        await using var command = new SqlCommand(sql, connection);
        command.Parameters.Add("@IdAppointment", SqlDbType.Int).Value = idAppointment;

        await using var reader = await command.ExecuteReaderAsync();
        await reader.ReadAsync();

        return new AppointmentDetailsDto
        {
            IdAppointment = reader.GetInt32(reader.GetOrdinal("IdAppointment")),
            IdPatient = reader.GetInt32(reader.GetOrdinal("IdPatient")),
            IdDoctor = reader.GetInt32(reader.GetOrdinal("IdDoctor")),
            AppointmentDate = reader.GetDateTime(reader.GetOrdinal("AppointmentDate")),
            Status = reader.GetString(reader.GetOrdinal("Status")),
            Reason = reader.GetString(reader.GetOrdinal("Reason")),
            InternalNotes = reader.IsDBNull(reader.GetOrdinal("InternalNotes"))
                ? null
                : reader.GetString(reader.GetOrdinal("InternalNotes")),
            CreatedAt = reader.GetDateTime(reader.GetOrdinal("CreatedAt")),
            PatientFullName = reader.GetString(reader.GetOrdinal("PatientFullName")),
            PatientEmail = reader.GetString(reader.GetOrdinal("PatientEmail")),
            PatientPhoneNumber = reader.GetString(reader.GetOrdinal("PatientPhoneNumber")),
            DoctorFullName = reader.GetString(reader.GetOrdinal("DoctorFullName")),
            DoctorLicenseNumber = reader.GetString(reader.GetOrdinal("DoctorLicenseNumber")),
            SpecializationName = reader.GetString(reader.GetOrdinal("SpecializationName"))
        };
    }
}
