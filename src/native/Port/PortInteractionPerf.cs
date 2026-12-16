#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;

// One observation covers the interval between consecutive ProcessFrame callbacks. Keep the
// raw touches separate from the mouse events synthesized by touch_input.gd.
sealed class PortInteractionPerf
{
	internal readonly record struct Frame(double EndMs, double Dt, double Logic, double Render,
		int G0, int G1, int G2, double Pause, bool Paced, bool Overflow, double Pipelines, double Metal);

	struct Touch
	{
		public int Down, Up, Drag, Fingers;
	}

	const double TailMs = 1000;
	readonly Dictionary<int, Window> _windows = new();
	Touch _touch;
	int _previousTarget;
	double _activeUntil;

	internal void Contact(bool pressed)
	{
		if (pressed)
		{
			_touch.Down++;
			_touch.Fingers++;
		}
		else
		{
			_touch.Up++;
			_touch.Fingers = Math.Max(0, _touch.Fingers - 1);
		}
	}

	internal void Drag() => _touch.Drag++;

	// Godot can stop delivering frames altogether while inactive. Drop the suspended
	// interval and any touches that may never have received a release.
	internal void ResetInput()
	{
		_previousTarget = 0;
		_activeUntil = 0;
		_touch = default;
	}

	internal void Record(int target, in Frame frame)
	{
		if (target <= 0)
		{
			ResetInput();
			return;
		}
		if (_touch.Fingers + _touch.Down + _touch.Up + _touch.Drag > 0)
			_activeUntil = frame.EndMs + TailMs;
		// Include a stall that began inside the interaction, even if it ended much later.
		// Drop intervals spanning an adaptive or manual frame-rate change.
		if (target == _previousTarget && frame.EndMs - frame.Dt < _activeUntil)
		{
			if (!_windows.TryGetValue(target, out var window))
				_windows.Add(target, window = new Window(target));
			window.Add(frame, _touch);
		}
		_previousTarget = target;
		_touch.Down = _touch.Up = _touch.Drag = 0;
	}

	internal void Flush(double now, Action<string> write)
	{
		foreach (var window in _windows.Values)
			window.Flush(now, write);
	}

	// Reuse storage between 15-second summaries. Only format the worst sample per target.
	sealed class Window(int target)
	{
		readonly List<double> _times = new(2048);
		int _over15, _over2, _down, _up, _drag;
		Frame _worst;
		Touch _events;

		public void Add(in Frame frame, Touch touch)
		{
			_times.Add(frame.Dt);
			if (frame.Dt * target > 1500) _over15++;
			if (frame.Dt * target > 2000) _over2++;
			_down += touch.Down;
			_up += touch.Up;
			_drag += touch.Drag;
			if (frame.Dt > _worst.Dt)
			{
				_worst = frame;
				_events = touch;
			}
		}

		public void Flush(double now, Action<string> write)
		{
			if (_times.Count == 0) return;
			_times.Sort();
			double P(double q) => _times[(int)(_times.Count * q)]; // same convention as PortPerf.Stats
			var w = _worst;
			write(string.Create(CultureInfo.InvariantCulture,
				$"[PERF] interaction t={now / 1000:F0}s target={target}Hz frames={_times.Count} p95={P(0.95):F1}ms p99={P(0.99):F1}ms " +
				$">1.5x={_over15} >2x={_over2} down={_down} up={_up} drag={_drag} worstAt={w.EndMs / 1000:F2}s dt={w.Dt:F1}ms " +
				$"logic={w.Logic:F1}ms render={w.Render:F1}ms other={w.Dt - w.Logic - w.Render:F1}ms " +
				$"gc={w.G0}/{w.G1}/{w.G2} gcPause={w.Pause:F1}ms paced={(w.Paced ? 1 : 0)} overflow={(w.Overflow ? 1 : 0)} " +
				$"pipelines+={w.Pipelines:F0} metal+={w.Metal:F1}ms fingers={_events.Fingers} events={_events.Down}/{_events.Up}/{_events.Drag}"));
			_times.Clear();
			_over15 = _over2 = _down = _up = _drag = 0;
			_worst = default;
		}
	}
}
