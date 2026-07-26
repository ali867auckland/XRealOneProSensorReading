"""Parser for the glasses factory-calibration JSON (glasses_config_*.json),
fetched at session start by GlassesMetadataConsumer.cs from the control port.

Schema (per Skarian/one-xr XrDeviceConfigParser; glasses_version 7/8 validated):
  $.FSN                       serial number
  $.glasses_version           int
  $.last_modified_time        "yyyy-MM-dd HH:mm:ss"
  $.RGB_camera.device_1       Eye camera factory intrinsics:
      fc [fx, fy]  cc [cx, cy]  kc [k1,k2,p1,p2,k3]  resolution [w, h]
      rolling-shutter time (s), camera_model "radial"
  $.SLAM_camera.device_1      (if present) imu_p_cam / imu_q_cam extrinsic
                              + radial intrinsics
  $.IMU.device_1              accel_bias, gyro_bias, bias_temperature,
                              gyro_bias_temp_data [[temp, bx, by, bz], ...],
                              noise model, calibration matrices
  $.display / $.display_distortion   per-eye display calibration

Usage:
    cfg = GlassesConfig("glasses_config_20260725_143000.json")
    print(cfg.rgb_intrinsics)          # dict with fx, fy, cx, cy, dist, resolution
    print(cfg.gyro_bias_at(31.5))      # temperature-interpolated gyro bias
    K, dist = cfg.rgb_camera_matrix()  # OpenCV-style K (3x3 nested list) + dist

NOTE: intrinsics are for the FACTORY resolution in the config. If the recorded
rgbpose_*.bin resolution differs, scale: fx' = fx * (rec_w / cfg_w), etc.
"""
import json


class GlassesConfig:
    def __init__(self, path):
        with open(path) as f:
            self.raw = json.load(f)

    # ---- identity ----
    @property
    def serial(self):
        return self.raw.get("FSN")

    @property
    def glasses_version(self):
        return self.raw.get("glasses_version")

    @property
    def last_modified(self):
        return self.raw.get("last_modified_time")

    # ---- RGB camera (the Eye) ----
    def _camera_device(self, block):
        node = self.raw.get(block) or {}
        return node.get("device_1")

    @property
    def rgb_intrinsics(self):
        """dict(fx, fy, cx, cy, dist=[k1,k2,p1,p2,k3], resolution=(w,h),
        rolling_shutter_s) or None if the config has no RGB block."""
        dev = self._camera_device("RGB_camera")
        if not dev:
            return None
        fc, cc, kc = dev.get("fc"), dev.get("cc"), dev.get("kc")
        res = dev.get("resolution")
        out = {
            "fx": fc[0], "fy": fc[1],
            "cx": cc[0], "cy": cc[1],
            "dist": list(kc) if kc else None,          # [k1, k2, p1, p2, k3]
            "resolution": tuple(res) if res else None,
            "camera_model": dev.get("camera_model"),
        }
        for key in ("rs_time", "rolling_shutter_time", "line_time"):
            if key in dev:
                out["rolling_shutter_s"] = dev[key]
        return out

    def rgb_camera_matrix(self, record_width=None, record_height=None):
        """OpenCV-style K (3x3 nested list) + distortion list, optionally
        scaled from the factory resolution to a recorded resolution."""
        intr = self.rgb_intrinsics
        if intr is None:
            return None, None
        fx, fy, cx, cy = intr["fx"], intr["fy"], intr["cx"], intr["cy"]
        if record_width and intr["resolution"]:
            sx = record_width / intr["resolution"][0]
            sy = (record_height or record_width) / intr["resolution"][1] \
                if record_height else sx
            fx, cx = fx * sx, cx * sx
            fy, cy = fy * sy, cy * sy
        K = [[fx, 0.0, cx], [0.0, fy, cy], [0.0, 0.0, 1.0]]
        return K, intr["dist"]

    # ---- SLAM camera extrinsic (IMU -> camera), if present ----
    @property
    def imu_to_camera(self):
        """dict(translation=[x,y,z], rotation_quat=[x,y,z,w]) or None."""
        dev = self._camera_device("SLAM_camera")
        if not dev or "imu_p_cam" not in dev:
            return None
        return {"translation": dev["imu_p_cam"], "rotation_quat": dev["imu_q_cam"]}

    # ---- IMU calibration ----
    @property
    def imu(self):
        node = self.raw.get("IMU") or {}
        return node.get("device_1")

    @property
    def accel_bias(self):
        dev = self.imu
        return dev.get("accel_bias") if dev else None

    @property
    def gyro_bias(self):
        dev = self.imu
        return dev.get("gyro_bias") if dev else None

    @property
    def gyro_bias_temp_table(self):
        """[[temp_c, bx, by, bz], ...] sorted by temperature, or None."""
        dev = self.imu
        if not dev or "gyro_bias_temp_data" not in dev:
            return None
        return sorted(dev["gyro_bias_temp_data"], key=lambda r: r[0])

    def gyro_bias_at(self, temperature_c):
        """Factory gyro bias linearly interpolated for a temperature (the same
        model one-xr uses). Falls back to the static gyro_bias if no table."""
        table = self.gyro_bias_temp_table
        if not table:
            return self.gyro_bias
        if temperature_c <= table[0][0]:
            return table[0][1:4]
        if temperature_c >= table[-1][0]:
            return table[-1][1:4]
        for lo, hi in zip(table, table[1:]):
            if lo[0] <= temperature_c <= hi[0]:
                span = hi[0] - lo[0]
                t = (temperature_c - lo[0]) / span if span > 0 else 0.0
                return [lo[i] + t * (hi[i] - lo[i]) for i in range(1, 4)]
        return self.gyro_bias

    def summary(self):
        lines = [f"serial={self.serial} glasses_version={self.glasses_version} "
                 f"modified={self.last_modified}"]
        intr = self.rgb_intrinsics
        if intr:
            lines.append(f"RGB: fx={intr['fx']:.1f} fy={intr['fy']:.1f} "
                         f"cx={intr['cx']:.1f} cy={intr['cy']:.1f} "
                         f"res={intr['resolution']} dist={intr['dist']}")
        else:
            lines.append("RGB: no factory intrinsics in config")
        ext = self.imu_to_camera
        lines.append(f"IMU->cam extrinsic: {ext}" if ext
                     else "IMU->cam extrinsic: not present")
        if self.imu:
            lines.append(f"IMU: accel_bias={self.accel_bias} gyro_bias={self.gyro_bias} "
                         f"temp_table_points="
                         f"{len(self.gyro_bias_temp_table or [])}")
        return "\n".join(lines)


if __name__ == "__main__":
    import sys
    print(GlassesConfig(sys.argv[1]).summary())
