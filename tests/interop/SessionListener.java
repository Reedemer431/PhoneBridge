package org.phonebridge.platform;

@FunctionalInterface
public interface SessionListener {
    void onEventV1(int kind, int link, long pathId, byte[] bytes);
}
