package org.phonebridge.platform;

import java.nio.file.Path;

/** Exercises the JNI symbol on a desktop JVM using a desktop build of the Android crate. */
public final class NativeProbe {
    private native long runLocalV1();

    public static void main(String[] args) {
        if (args.length != 1) {
            throw new IllegalArgumentException("Supply the path to the desktop build of phonebridge-android.");
        }
        System.load(Path.of(args[0]).toAbsolutePath().toString());
        long result = new NativeProbe().runLocalV1();
        long received = result & 0xff;
        long displayed = (result >>> 8) & 0xff;
        long acknowledgments = (result >>> 16) & 0xff;
        long pending = (result >>> 24) & 0xff;
        boolean leadingZero = (result & (1L << 32)) != 0;
        boolean versionRejected = (result & (1L << 33)) != 0;
        System.out.printf("desktop JVM JNI: received=%d displayed=%d acknowledgments=%d pending=%d leadingZero=%b versionRejected=%b%n",
                received, displayed, acknowledgments, pending, leadingZero, versionRejected);
        if (received != 2 || displayed != 1 || acknowledgments != 2 || pending != 0 || !leadingZero || !versionRejected) {
            throw new AssertionError("Desktop JNI probe failed.");
        }
    }
}
