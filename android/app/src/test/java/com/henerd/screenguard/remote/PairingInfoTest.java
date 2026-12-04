package com.henerd.screenguard.remote;

import org.junit.Test;
import static org.junit.Assert.*;

public final class PairingInfoTest {
    @Test public void acceptsPrivateIpv4Networks() {
        assertTrue(PairingInfo.isPrivateHost("192.168.0.208"));
        assertTrue(PairingInfo.isPrivateHost("10.0.0.1"));
        assertTrue(PairingInfo.isPrivateHost("172.16.0.1"));
        assertTrue(PairingInfo.isPrivateHost("172.31.255.254"));
    }
    @Test public void rejectsPublicDnsLoopbackAndMalformedAddresses() {
        for (String address : new String[] { "175.10.0.51", "8.8.8.8", "localhost", "127.0.0.1", "192.168.0.999", "192.168.00.1", "172.32.0.1", "192.168.1.1/stop" }) {
            assertFalse(address, PairingInfo.isPrivateHost(address));
        }
    }
}
