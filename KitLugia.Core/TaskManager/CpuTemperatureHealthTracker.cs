using System;

namespace KitLugia.Core.TaskManager
{
    /// <summary>Estado observável da fonte de temperatura da CPU.</summary>
    public enum CpuTemperatureHealthState
    {
        Unavailable,
        Updating,
        Unchanged
    }

    /// <summary>
    /// Distingue uma leitura que varia de uma fonte que permanece congelada.
    /// Não descarta nem altera a temperatura: apenas classifica sua atualização.
    /// </summary>
    public sealed class CpuTemperatureHealthTracker
    {
        private readonly object _sync = new();
        private readonly TimeSpan _unchangedAfter;
        private readonly double _minimumChangeC;
        private bool _hasValue;
        private double _lastValueC;
        private DateTime _lastChangeUtc;
        private CpuTemperatureHealthState _state = CpuTemperatureHealthState.Unavailable;

        public CpuTemperatureHealthTracker(TimeSpan? unchangedAfter = null, double minimumChangeC = 0.25)
        {
            _unchangedAfter = unchangedAfter ?? TimeSpan.FromSeconds(45);
            _minimumChangeC = Math.Max(0.05, minimumChangeC);
        }

        public CpuTemperatureHealthState State
        {
            get { lock (_sync) return _state; }
        }

        public CpuTemperatureHealthState Observe(double? temperatureC, DateTime timestampUtc)
        {
            lock (_sync)
            {
                if (!temperatureC.HasValue || double.IsNaN(temperatureC.Value) ||
                    double.IsInfinity(temperatureC.Value) || temperatureC.Value <= 0 || temperatureC.Value >= 200)
                {
                    _hasValue = false;
                    _state = CpuTemperatureHealthState.Unavailable;
                    return _state;
                }

                double current = temperatureC.Value;
                if (!_hasValue || Math.Abs(current - _lastValueC) >= _minimumChangeC || timestampUtc < _lastChangeUtc)
                {
                    _hasValue = true;
                    _lastValueC = current;
                    _lastChangeUtc = timestampUtc;
                    _state = CpuTemperatureHealthState.Updating;
                    return _state;
                }

                _state = timestampUtc - _lastChangeUtc >= _unchangedAfter
                    ? CpuTemperatureHealthState.Unchanged
                    : CpuTemperatureHealthState.Updating;
                return _state;
            }
        }
    }
}
