using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using System.Data;
using API.DTOs;

namespace API.Controllers;

[ApiController]
[Route("api/[controller]")]
public class AppointmentsController : ControllerBase
{
    private readonly IConfiguration _configuration;
    private readonly string  _connectionString;
    
    public AppointmentsController(IConfiguration configuration)
    {
        _configuration = configuration;
        _connectionString = _configuration.GetConnectionString("DefaultConnection")
            ?? throw new InvalidOperationException("No connection string configured");
    }

    [HttpGet]
    public async Task<IActionResult> GetAppointments([FromQuery] string? status, [FromQuery] string? patientLastName)
    {
        var appointments = new List<AppointmentListDto>();

        await using var connection = new SqlConnection(_connectionString);
        await using var command = new SqlCommand("""
                                             SELECT 
                                                 a.IdAppointment, a.AppointmentDate, a.Status, a.Reason,
                                                 p.FirstName + N' ' + p.LastName AS PatientFullName,
                                                 p.Email AS PatientEmail
                                             FROM dbo.Appointments a
                                             JOIN dbo.Patients p ON p.IdPatient = a.IdPatient
                                             WHERE (@Status IS NULL OR a.Status = @Status)
                                               AND (@PatientLastName IS NULL OR p.LastName = @PatientLastName)
                                             ORDER BY a.AppointmentDate;
                                             """, connection);
        
        command.Parameters.Add("@Status", SqlDbType.NVarChar, 50)
            .Value = (object?)status ?? DBNull.Value;
        command.Parameters.Add("@PatientLastName", SqlDbType.NVarChar, 100)
            .Value = (object?)patientLastName ?? DBNull.Value;

        await connection.OpenAsync();
        await using var reader = await command.ExecuteReaderAsync();

        while (await reader.ReadAsync())
        {
            appointments.Add(new AppointmentListDto
            {
                IdAppointment = reader.GetInt32(reader.GetOrdinal("IdAppointment")),
                AppointmentDate = reader.GetDateTime(reader.GetOrdinal("AppointmentDate")),
                Status = reader.GetString(reader.GetOrdinal("Status")),
                Reason = reader.GetString(reader.GetOrdinal("Reason")),
                PatientFullName = reader.GetString(reader.GetOrdinal("PatientFullName")),
                PatientEmail = reader.GetString(reader.GetOrdinal("PatientEmail"))
            });
        }
        return Ok(appointments);
    }

    [HttpGet("{idAppointment}")]
    public async Task<IActionResult> GetAppointmentDetails(int idAppointment)
    {
        await using var connection = new SqlConnection(_connectionString);
        await using var command = new SqlCommand("""
                SELECT 
                    a.IdAppointment, a.AppointmentDate, a.Status, a.Reason, a.InternalNotes, a.CreatedAt,
                    p.FirstName + N' ' + p.LastName AS PatientFullName, p.Email AS PatientEmail, p.Phone AS PatientPhone,
                    d.FirstName + N' ' + d.LastName AS DoctorFullName, d.LicenseNumber AS DoctorLicenseNumber,
                    s.Name AS SpecializationName
                FROM dbo.Appointments a
                JOIN dbo.Patients p ON p.IdPatient = a.IdPatient
                JOIN dbo.Doctors d ON d.IdDoctor = a.IdDoctor
                JOIN dbo.Specializations s ON s.IdSpecialization = d.IdSpecialization
                WHERE a.IdAppointment = @IdAppointment;
                """, connection);
        
        command.Parameters.Add("@IdAppointment", SqlDbType.Int).Value = idAppointment;

        await connection.OpenAsync();
        await using var reader = await command.ExecuteReaderAsync();

        if (!await reader.ReadAsync())
        {
            return NotFound(new ErrorResponseDto {ErrorMessage = "Appointment nie istnieje."});
        }

        var details = new AppointmentDetailsDto
        {
            IdAppointment = reader.GetInt32(reader.GetOrdinal("IdAppointment")),
            AppointmentDate = reader.GetDateTime(reader.GetOrdinal("AppointmentDate")),
            Status = reader.GetString(reader.GetOrdinal("Status")),
            Reason = reader.GetString(reader.GetOrdinal("Reason")),
            InternalNotes = reader.IsDBNull(reader.GetOrdinal("InternalNotes"))
                ? ""
                : reader.GetString(reader.GetOrdinal("InternalNotes")),
            CreatedAt = reader.GetDateTime(reader.GetOrdinal("CreatedAt")),
            PatientFullName = reader.GetString(reader.GetOrdinal("PatientFullName")),
            PatientEmail = reader.GetString(reader.GetOrdinal("PatientEmail")),
            PatientPhone = reader.IsDBNull(reader.GetOrdinal("PatientPhone"))
                ? ""
                : reader.GetString(reader.GetOrdinal("PatientPhone")),
            DoctorFullName = reader.GetString(reader.GetOrdinal("DoctorFullName")),
            DoctorLicenseNumber = reader.GetString(reader.GetOrdinal("DoctorLicenseNumber")),
            SpecializationName = reader.GetString(reader.GetOrdinal("SpecializationName"))
        };

        return Ok(details);
    }
    
    [HttpPost]
    public async Task<IActionResult> CreateAppointment([FromBody] CreateAppointmentRequestDto request)
    {
        if (request.AppointmentDate < DateTime.Now)
            return BadRequest(new ErrorResponseDto { ErrorMessage = "Termin wizyty nie może być w przeszłości." });
        
        if (string.IsNullOrWhiteSpace(request.Reason) || request.Reason.Length > 250)
            return BadRequest(new ErrorResponseDto { ErrorMessage = "Opis wizyty jest wymagany i nie może przekraczać 250 znaków." });

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();
    
        await using var checkConflictCmd = new SqlCommand("""
            SELECT COUNT(1) FROM dbo.Appointments 
            WHERE IdDoctor = @IdDoctor AND AppointmentDate = @AppointmentDate AND Status != 'Cancelled';
            """, connection);
        checkConflictCmd.Parameters.Add("@IdDoctor", SqlDbType.Int).Value = request.IdDoctor;
        checkConflictCmd.Parameters.Add("@AppointmentDate", SqlDbType.DateTime).Value = request.AppointmentDate;

        var conflictCount = (int)(await checkConflictCmd.ExecuteScalarAsync() ?? 0);
        if (conflictCount > 0)
        {
            return Conflict(new ErrorResponseDto { ErrorMessage = "Lekarz ma już zaplanowaną wizytę w tym terminie." });
        }
    
        await using var insertCmd = new SqlCommand("""
            INSERT INTO dbo.Appointments (IdPatient, IdDoctor, AppointmentDate, Reason, Status, CreatedAt)
            OUTPUT INSERTED.IdAppointment
            VALUES (@IdPatient, @IdDoctor, @AppointmentDate, @Reason, 'Scheduled', GETDATE());
            """, connection);

        insertCmd.Parameters.Add("@IdPatient", SqlDbType.Int).Value = request.IdPatient;
        insertCmd.Parameters.Add("@IdDoctor", SqlDbType.Int).Value = request.IdDoctor;
        insertCmd.Parameters.Add("@AppointmentDate", SqlDbType.DateTime).Value = request.AppointmentDate;
        insertCmd.Parameters.Add("@Reason", SqlDbType.NVarChar, 250).Value = request.Reason;

        try
        {
            var newId = (int)(await insertCmd.ExecuteScalarAsync() ?? 0);
            return CreatedAtAction(nameof(GetAppointmentDetails), new { idAppointment = newId }, request);
        }
        catch (SqlException ex) when (ex.Number == 547)
        {
            return BadRequest(new ErrorResponseDto { ErrorMessage = "Podany pacjent lub lekarz nie istnieje." });
        }
    }
    
    [HttpDelete("{idAppointment}")]
    public async Task<IActionResult> DeleteAppointment(int idAppointment)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();

        await using var checkCmd = new SqlCommand("SELECT Status FROM dbo.Appointments WHERE IdAppointment = @IdAppointment", connection);
        checkCmd.Parameters.Add("@IdAppointment", SqlDbType.Int).Value = idAppointment;
    
        var statusObj = await checkCmd.ExecuteScalarAsync();
    
        if (statusObj == null)
            return NotFound(new ErrorResponseDto { ErrorMessage = "Wizyta nie istnieje." });

        var status = statusObj.ToString();
        if (status == "Completed")
            return Conflict(new ErrorResponseDto { ErrorMessage = "Nie można usunąć zakończonej wizyty." });

        await using var deleteCmd = new SqlCommand("""
            DELETE FROM dbo.Appointments WHERE IdAppointment = @IdAppointment
            """, connection);
        deleteCmd.Parameters.Add("@IdAppointment", SqlDbType.Int).Value = idAppointment;
        await deleteCmd.ExecuteNonQueryAsync();

        return NoContent();
    }
}