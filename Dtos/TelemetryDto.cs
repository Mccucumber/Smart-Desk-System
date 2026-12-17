namespace AKÇALMASİS.Dtos;

public record TelemetryRequestDto(
    string DeskId,
    string DeskName,
    bool IsOccupied,
    bool IsBreak,
    string? CardUid,
    double Temperature,
    int DistanceCm,
    bool Motion
);

public record WifiConfigDto(
    bool Enabled,
    string Ssid,
    string Password
);

public record TelemetryResponseDto(
    bool Ok,
    bool AccessGranted,
    bool? LockCommand,
    string? ReservedBy,
    WifiConfigDto WifiConfig
);

public record BusySlotDto(
    DateTime Start,
    DateTime End
);

public record PublicDeskDto(
    string DeskId,
    string DeskName,
    string Status,
    bool IsOnline,
    double Temperature,
    string? CardError,
    IEnumerable<BusySlotDto> Busy
);

public record TelemetryLogDto(
    DateTime Timestamp,
    double Temperature,
    bool IsOccupied
);