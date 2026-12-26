package com.hexter.xrbrush;

import android.hardware.camera2.CameraCaptureSession;
import android.hardware.camera2.CameraDevice;

// Camera2 state callbacks are abstract classes, not interfaces, so
// Unity's AndroidJavaProxy cannot implement them ("CameraDevice$
// StateCallback is not an interface" at runtime, frames never
// arrive). This bridge subclasses them in Java and forwards to a
// plain interface, which AndroidJavaProxy can implement from C#.
// Compiled by Unity as an Android Java source plugin.
public class CameraBridge {

    public interface Listener {
        void onCameraOpened(Object device);
        void onCameraDisconnected();
        void onCameraError(int error);
        void onSessionConfigured(Object session);
        void onSessionConfigureFailed();
    }

    public static CameraDevice.StateCallback deviceCallback(
            final Listener listener) {
        return new CameraDevice.StateCallback() {
            @Override
            public void onOpened(CameraDevice device) {
                listener.onCameraOpened(device);
            }

            @Override
            public void onDisconnected(CameraDevice device) {
                try { device.close(); } catch (Exception ignored) { }
                listener.onCameraDisconnected();
            }

            @Override
            public void onError(CameraDevice device, int error) {
                try { device.close(); } catch (Exception ignored) { }
                listener.onCameraError(error);
            }
        };
    }

    public static CameraCaptureSession.StateCallback sessionCallback(
            final Listener listener) {
        return new CameraCaptureSession.StateCallback() {
            @Override
            public void onConfigured(CameraCaptureSession session) {
                listener.onSessionConfigured(session);
            }

            @Override
            public void onConfigureFailed(CameraCaptureSession session) {
                listener.onSessionConfigureFailed();
            }
        };
    }
}
