using System.ComponentModel.DataAnnotations;

namespace RailFlow.Live.Models;
public sealed record RegisterRequest([Required, EmailAddress] string Email, [Required, MinLength(10)] string Password, [Required, MaxLength(120)] string FullName);
public sealed record LoginRequest([Required, EmailAddress] string Email, [Required] string Password);
public sealed record BookingRequest(int ServiceId, DateOnly TravelDate, int FromStop, int ToStop, string TravelClass, List<PassengerRequest> Passengers, Guid IdempotencyKey);
public sealed record PassengerRequest(string FullName, int Age, string Gender);
public sealed record PayRequest(bool SimulateSuccess = true);
public sealed record BookingSummary(Guid Id, string Reference, string Status, decimal Total, DateTime? HoldExpiresUtc, string TrainName, string TrainNumber, string FromStation, string ToStation, DateOnly TravelDate);
public sealed class ApiError(string code, string message)
{
    public string Code { get; } = code;
    public string Message { get; } = message;
}
public sealed class BookingException(string code, string message, int status = 409) : Exception(message)
{
    public string Code { get; } = code;
    public int Status { get; } = status;
}
