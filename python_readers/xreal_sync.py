"""Session clock mapping for the XREAL capture pipeline.

CaptureManager writes sync_*.txt at recording start:
    unix_start_ms=1784936947443
    timestamp_ns_at_start=123456789012
    unity_start_time=12.34
    device=xreal_one_pro
    ...

Every stream's per-sample preamble timestamp_ns is on the SESSION STOPWATCH
clock. The anchor pair (unix_start_ms, timestamp_ns_at_start) was captured at
the same instant, so:

    t_wall_ms = unix_start_ms + (timestamp_ns - timestamp_ns_at_start) / 1e6

This maps any sample to wall-clock unix milliseconds — the common axis shared
with the HLTO laptop recording (same model as the ML2 pipeline).

Sensor-native timestamps (glasses device clock in glasses_imu accel_ts/gyro_ts,
Android boottime in phone_imu, XREAL device_timestamp in rgbpose) are separate
clock domains: use them for intra-stream analysis (jitter, true sensor rate),
never for cross-stream alignment.
"""


class SessionSync:
    def __init__(self, sync_path):
        self.fields = {}
        with open(sync_path) as f:
            for line in f:
                line = line.strip()
                if "=" in line:
                    k, v = line.split("=", 1)
                    self.fields[k] = v

        self.unix_start_ms = int(self.fields["unix_start_ms"])
        # Older sync files (pre-fix) lack the ns anchor; fall back to
        # first-sample anchoring in that case (pass anchor_ns explicitly).
        self.timestamp_ns_at_start = int(self.fields.get("timestamp_ns_at_start", -1))

    def to_unix_ms(self, timestamp_ns, anchor_ns=None):
        """Session stopwatch ns -> unix wall-clock ms."""
        anchor = self.timestamp_ns_at_start if anchor_ns is None else anchor_ns
        if anchor < 0:
            raise ValueError(
                "sync file has no timestamp_ns_at_start — pass anchor_ns "
                "(e.g. the first sample's timestamp_ns) explicitly")
        return self.unix_start_ms + (timestamp_ns - anchor) / 1e6

    def __repr__(self):
        return f"SessionSync(unix_start_ms={self.unix_start_ms}, " \
               f"timestamp_ns_at_start={self.timestamp_ns_at_start}, " \
               f"device={self.fields.get('device')})"


if __name__ == "__main__":
    import sys
    s = SessionSync(sys.argv[1])
    print(s)
    from datetime import datetime, timezone
    print("session start (UTC):",
          datetime.fromtimestamp(s.unix_start_ms / 1000, tz=timezone.utc).isoformat())
