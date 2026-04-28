var builder = WebApplication.CreateBuilder(args);

builder.Services.AddControllers();

var app = builder.Build();

app.UseHttpsRedirection();
app.MapGet("/", () => Results.Ok(new
{
    message = "Clinic API is running.",
    endpoints = new[]
    {
        "/api/appointments",
        "/api/appointments/{idAppointment}"
    }
}));
app.MapControllers();

app.Run();