package com.henerd.screenguard.remote;

import org.json.JSONException;
import org.json.JSONObject;

final class PairingInfo {
    final String host;
    final int port;
    final String fingerprint;
    final String name;
    final String code;
    final String token;

    PairingInfo(String host, int port, String fingerprint, String name, String code, String token) {
        this.host = host;
        this.port = port;
        this.fingerprint = fingerprint;
        this.name = name;
        this.code = code;
        this.token = token;
    }

    static PairingInfo parse(String value, boolean qr) throws JSONException {
        JSONObject json = new JSONObject(value);
        String host = json.getString("host");
        int port = json.getInt("port");
        String fingerprint = json.getString("fingerprint");
        String code = qr ? json.getString("code") : "";
        String token = qr ? "" : json.getString("token");
        if (json.optInt("v") != 1 || !isPrivateHost(host) || port < 1024 || port > 65535
                || !fingerprint.matches("[a-fA-F0-9]{64}") || qr && !code.matches("[0-9]{8}")
                || !qr && !token.matches("[A-Za-z0-9_-]{43}")) {
            throw new JSONException("Screen Guard 연결 QR이 아니야.");
        }
        String name = json.optString("name", "내 PC");
        if (name.length() > 60) name = name.substring(0, 60);
        return new PairingInfo(host, port, fingerprint, name, code, token);
    }

    static boolean isPrivateHost(String host) {
        if (host == null || !host.matches("[0-9]{1,3}(\\.[0-9]{1,3}){3}")) return false;
        String[] pieces = host.split("\\.");
        int[] bytes = new int[4];
        for (int i = 0; i < 4; i++) {
            bytes[i] = Integer.parseInt(pieces[i]);
            if (bytes[i] > 255 || pieces[i].length() > 1 && pieces[i].startsWith("0")) return false;
        }
        return bytes[0] == 10 || bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31
                || bytes[0] == 192 && bytes[1] == 168;
    }

    PairingInfo connected(String sessionToken) {
        if (sessionToken == null || !sessionToken.matches("[A-Za-z0-9_-]{43}")) throw new IllegalArgumentException("PC 인증키가 올바르지 않아.");
        return new PairingInfo(host, port, fingerprint, name, "", sessionToken);
    }

    String save() throws JSONException {
        return new JSONObject().put("v", 1).put("host", host).put("port", port)
                .put("fingerprint", fingerprint).put("name", name).put("token", token).toString();
    }
}
