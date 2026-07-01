using apbd_cw6.DTOs;
using apbd_cw6.Services;
using Microsoft.AspNetCore.Mvc;

namespace apbd_cw6.Controllers;

[ApiController]
[Route("api/appointments")]
public class AppointmentsController : ControllerBase
{
    private readonly AppointmentService _appointmentService;

    public AppointmentsController(AppointmentService appointmentService)
    {
        _appointmentService = appointmentService;
    }

    [HttpGet]
    public async Task<ActionResult<List<AppointmentListDto>>> GetAppointments(
        [FromQuery] string? status, [FromQuery] string? patientLastName)
    {
        var appointments = await _appointmentService.GetAppointmentsAsync(status, patientLastName);
        return Ok(appointments);
    }

    [HttpGet("{idAppointment:int}")]
    public async Task<ActionResult<AppointmentDetailsDto>> GetAppointmentDetails(int idAppointment)
    {
        var appointment = await _appointmentService.GetAppointmentDetailsAsync(idAppointment);
        if (appointment is null)
        {
            return NotFound(new ErrorResponseDto { Error = "Appointment not found." });
        }

        return Ok(appointment);
    }

    [HttpPost]
    public async Task<ActionResult<AppointmentDetailsDto>> CreateAppointment(CreateAppointmentRequestDto request)
    {
        var result = await _appointmentService.CreateAppointmentAsync(request);

        return result.Status switch
        {
            ServiceResultStatus.Ok => CreatedAtAction(
                nameof(GetAppointmentDetails), new { idAppointment = result.Value!.IdAppointment }, result.Value),
            ServiceResultStatus.ValidationError => BadRequest(new ErrorResponseDto { Error = result.Error! }),
            ServiceResultStatus.Conflict => Conflict(new ErrorResponseDto { Error = result.Error! }),
            _ => BadRequest(new ErrorResponseDto { Error = result.Error ?? "Unable to create appointment." })
        };
    }

    [HttpPut("{idAppointment:int}")]
    public async Task<ActionResult<AppointmentDetailsDto>> UpdateAppointment(
        int idAppointment, UpdateAppointmentRequestDto request)
    {
        var result = await _appointmentService.UpdateAppointmentAsync(idAppointment, request);

        return result.Status switch
        {
            ServiceResultStatus.Ok => Ok(result.Value),
            ServiceResultStatus.NotFound => NotFound(new ErrorResponseDto { Error = result.Error! }),
            ServiceResultStatus.ValidationError => BadRequest(new ErrorResponseDto { Error = result.Error! }),
            ServiceResultStatus.Conflict => Conflict(new ErrorResponseDto { Error = result.Error! }),
            _ => BadRequest(new ErrorResponseDto { Error = result.Error ?? "Unable to update appointment." })
        };
    }

    [HttpDelete("{idAppointment:int}")]
    public async Task<IActionResult> DeleteAppointment(int idAppointment)
    {
        var result = await _appointmentService.DeleteAppointmentAsync(idAppointment);

        return result.Status switch
        {
            ServiceResultStatus.Ok => NoContent(),
            ServiceResultStatus.NotFound => NotFound(new ErrorResponseDto { Error = result.Error! }),
            ServiceResultStatus.Conflict => Conflict(new ErrorResponseDto { Error = result.Error! }),
            _ => BadRequest(new ErrorResponseDto { Error = result.Error ?? "Unable to delete appointment." })
        };
    }
}
