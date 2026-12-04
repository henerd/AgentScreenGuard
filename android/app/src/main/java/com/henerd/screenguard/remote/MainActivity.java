package com.henerd.screenguard.remote;

import android.app.Activity;
import android.content.SharedPreferences;
import android.graphics.Color;
import android.graphics.Typeface;
import android.graphics.drawable.GradientDrawable;
import android.os.Bundle;
import android.view.View;
import android.widget.Button;
import android.widget.LinearLayout;
import android.widget.ScrollView;
import android.widget.TextView;
import com.google.mlkit.vision.barcode.common.Barcode;
import com.google.mlkit.vision.codescanner.GmsBarcodeScannerOptions;
import com.google.mlkit.vision.codescanner.GmsBarcodeScanning;
import org.json.JSONObject;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;

public final class MainActivity extends Activity {
    private final ExecutorService network = Executors.newSingleThreadExecutor();
    private PairingInfo peer;
    private TextView pcName, status;
    private Button stop, refresh, scan;
    private SharedPreferences preferences;
    private int generation;

    @Override public void onCreate(Bundle savedInstanceState) {
        super.onCreate(savedInstanceState);
        preferences = getSharedPreferences("paired_pc", MODE_PRIVATE);
        try { peer = PairingInfo.parse(preferences.getString("peer", ""), false); } catch (Exception ignored) { peer = null; }
        ScrollView scroll = new ScrollView(this);
        scroll.setFillViewport(true);
        scroll.setBackgroundColor(Color.rgb(245, 245, 247));
        LinearLayout root = new LinearLayout(this);
        root.setOrientation(LinearLayout.VERTICAL);
        root.setPadding(dp(24), dp(36), dp(24), dp(28));
        root.setOnApplyWindowInsetsListener((view, insets) -> {
            view.setPadding(dp(24) + insets.getSystemWindowInsetLeft(), dp(28) + insets.getSystemWindowInsetTop(),
                    dp(24) + insets.getSystemWindowInsetRight(), dp(24) + insets.getSystemWindowInsetBottom());
            return insets;
        });
        root.addView(label("PC 비상정지", 32, true));
        pcName = label(peer == null ? "연결된 PC 없음" : peer.name, 19, true);
        add(root, pcName, 32);
        status = label(peer == null ? "PC와 휴대폰을 같은 Wi-Fi에 연결한 뒤\nPC 설정 창의 QR을 스캔해 줘." : "상태를 확인해 줘.", 16, false);
        status.setMinHeight(dp(90));
        add(root, status, 16);
        stop = button("Screen Guard 종료", Color.rgb(185, 28, 28), Color.WHITE);
        LinearLayout.LayoutParams emergencyLayout = new LinearLayout.LayoutParams(-1, dp(112));
        emergencyLayout.topMargin = dp(28);
        root.addView(stop, emergencyLayout);
        refresh = button("상태 확인", Color.WHITE, Color.rgb(24, 24, 27));
        add(root, refresh, 18);
        scan = button(peer == null ? "PC QR 연결" : "다른 PC / 다시 연결", Color.rgb(228, 228, 231), Color.rgb(24, 24, 27));
        add(root, scan, 18);
        stop.setOnClickListener(view -> execute(true));
        refresh.setOnClickListener(view -> execute(false));
        scan.setOnClickListener(view -> scan());
        ready(true);
        scroll.addView(root);
        setContentView(scroll);
        if (peer != null) execute(false);
    }

    private void scan() {
        ready(false);
        GmsBarcodeScannerOptions options = new GmsBarcodeScannerOptions.Builder()
                .setBarcodeFormats(Barcode.FORMAT_QR_CODE).enableAutoZoom().build();
        GmsBarcodeScanning.getClient(this, options).startScan()
                .addOnSuccessListener(barcode -> {
                    try { pair(PairingInfo.parse(barcode.getRawValue(), true)); }
                    catch (Exception error) { status.setText("Screen Guard의 연결 QR을 스캔해 줘."); ready(true); }
                })
                .addOnCanceledListener(() -> ready(true))
                .addOnFailureListener(error -> { status.setText("QR 스캐너를 준비하지 못했어. 인터넷과 Google Play 서비스를 확인하고 다시 눌러 줘."); ready(true); });
    }

    private void pair(PairingInfo candidate) {
        final int operation = ++generation;
        status.setText("PC에 연결하는 중…");
        network.execute(() -> {
            try {
                JSONObject response = PcClient.request(candidate, "/pair", new JSONObject().put("code", candidate.code));
                if (!response.optBoolean("ok")) { result(operation, response.optString("message", "연결하지 못했어.")); return; }
                PairingInfo connected = candidate.connected(response.getString("token"));
                String saved = connected.save();
                runOnUiThread(() -> {
                    if (isDestroyed() || operation != generation) return;
                    peer = connected;
                    preferences.edit().putString("peer", saved).apply();
                    pcName.setText(peer.name);
                    scan.setText("다른 PC / 다시 연결");
                    status.setText("PC 연결 완료. 비상 정지 버튼으로 종료할 수 있어.");
                    ready(true);
                });
            } catch (Exception error) { result(operation, "PC에 연결하지 못했어. 같은 Wi-Fi인지, PC에서 Wi-Fi 연결을 허용했는지 확인해 줘."); }
        });
    }

    private void execute(boolean terminate) {
        if (peer == null) return;
        final PairingInfo target = peer;
        final int operation = ++generation;
        ready(false);
        status.setText(terminate ? "Screen Guard를 종료하는 중…" : "PC 상태 확인 중…");
        network.execute(() -> {
            try {
                JSONObject response = PcClient.request(target, terminate ? "/stop" : "/status", terminate ? new JSONObject() : null);
                result(operation, response.optString("message", "PC 응답을 확인하지 못했어."));
            } catch (Exception error) { result(operation, "PC에 연결되지 않아. 같은 Wi-Fi와 PC의 비상정지 연결 상태를 확인해 줘."); }
        });
    }

    private void result(int operation, String message) {
        runOnUiThread(() -> {
            if (isDestroyed() || operation != generation) return;
            status.setText(message);
            ready(true);
        });
    }

    private void ready(boolean enabled) {
        stop.setEnabled(enabled && peer != null);
        refresh.setEnabled(enabled && peer != null);
        scan.setEnabled(enabled);
    }

    private TextView label(String text, int size, boolean bold) {
        TextView view = new TextView(this);
        view.setText(text);
        view.setTextSize(size);
        view.setTextColor(Color.rgb(24, 24, 27));
        if (bold) view.setTypeface(Typeface.DEFAULT, Typeface.BOLD);
        return view;
    }

    private Button button(String text, int background, int foreground) {
        Button button = new Button(this);
        button.setText(text);
        button.setTextSize(18);
        button.setAllCaps(false);
        button.setTextColor(foreground);
        GradientDrawable shape = new GradientDrawable();
        shape.setColor(background);
        shape.setCornerRadius(dp(18));
        button.setBackground(shape);
        button.setMinHeight(dp(58));
        return button;
    }

    private void add(LinearLayout root, View view, int margin) {
        LinearLayout.LayoutParams layout = new LinearLayout.LayoutParams(-1, -2);
        layout.topMargin = dp(margin);
        root.addView(view, layout);
    }

    private int dp(int value) { return Math.round(value * getResources().getDisplayMetrics().density); }
    @Override protected void onDestroy() { generation++; network.shutdownNow(); super.onDestroy(); }
}
