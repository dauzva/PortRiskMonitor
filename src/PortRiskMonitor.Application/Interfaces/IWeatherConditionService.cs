namespace PortRiskMonitor.Application.Interfaces;

public interface IWeatherConditionService
{
    ushort GetWindSpeedKts();
    ushort GetWaveHeightDm();
    sbyte GetTemperatureC();
    byte GetHumidityPercent();
    string GetConditions();
}
