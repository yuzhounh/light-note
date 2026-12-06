package com.lightnote.app;

import android.app.Activity;
import android.content.Intent;
import android.net.Uri;
import android.provider.DocumentsContract;
import android.util.Base64;
import androidx.activity.result.ActivityResult;
import com.getcapacitor.JSObject;
import com.getcapacitor.Plugin;
import com.getcapacitor.PluginCall;
import com.getcapacitor.PluginMethod;
import com.getcapacitor.annotation.ActivityCallback;
import com.getcapacitor.annotation.CapacitorPlugin;
import java.io.IOException;
import java.io.OutputStream;
import java.util.UUID;

@CapacitorPlugin(name = "BackupFiles")
public class BackupFilesPlugin extends Plugin {
    private static final int MAX_CHUNK_TEXT = 256 * 1024;
    private String id;
    private Uri destination;
    private OutputStream output;
    private boolean choosing;

    @PluginMethod
    public synchronized void open(PluginCall call) {
        String name = call.getString("name");
        if (choosing || output != null) {
            call.reject("已有备份正在保存。");
            return;
        }
        if (name == null || !name.matches("[A-Za-z0-9._-]+\\.zip")) {
            call.reject("备份文件名无效。");
            return;
        }
        Intent intent = new Intent(Intent.ACTION_CREATE_DOCUMENT)
            .addCategory(Intent.CATEGORY_OPENABLE)
            .setType("application/zip")
            .putExtra(Intent.EXTRA_TITLE, name);
        choosing = true;
        try {
            startActivityForResult(call, intent, "onDestination");
        } catch (RuntimeException error) {
            choosing = false;
            call.reject("无法打开系统文件选择器。", error);
        }
    }

    @ActivityCallback
    private synchronized void onDestination(PluginCall call, ActivityResult result) {
        choosing = false;
        if (call == null) return;
        Intent data = result.getData();
        if (result.getResultCode() != Activity.RESULT_OK || data == null || data.getData() == null) {
            call.resolve(new JSObject().put("cancelled", true));
            return;
        }
        destination = data.getData();
        try {
            output = getContext().getContentResolver().openOutputStream(destination, "w");
            if (output == null) throw new IOException("No writable document stream");
            id = UUID.randomUUID().toString();
            call.resolve(new JSObject().put("id", id));
        } catch (IOException | RuntimeException error) {
            discardPartial();
            call.reject("无法写入备份文件。", error);
        }
    }

    @PluginMethod
    public synchronized void append(PluginCall call) {
        if (!owns(call)) return;
        String data = call.getString("data");
        if (data == null || data.length() > MAX_CHUNK_TEXT) {
            call.reject("备份数据块大小无效。");
            return;
        }
        try {
            output.write(Base64.decode(data, Base64.NO_WRAP));
            call.resolve();
        } catch (IOException | IllegalArgumentException error) {
            discardPartial();
            call.reject("写入备份文件失败。", error);
        }
    }

    @PluginMethod
    public synchronized void finish(PluginCall call) {
        if (!owns(call)) return;
        try {
            output.close();
            output = null;
            destination = null;
            id = null;
            call.resolve();
        } catch (IOException error) {
            discardPartial();
            call.reject("无法完成备份文件。", error);
        }
    }

    @PluginMethod
    public synchronized void abort(PluginCall call) {
        if (id != null && id.equals(call.getString("id"))) discardPartial();
        call.resolve();
    }

    @Override
    protected synchronized void handleOnDestroy() {
        discardPartial();
        super.handleOnDestroy();
    }

    private boolean owns(PluginCall call) {
        if (output != null && id != null && id.equals(call.getString("id"))) return true;
        call.reject("备份文件会话已结束。");
        return false;
    }

    private void discardPartial() {
        if (output != null) {
            try { output.close(); } catch (IOException ignored) { }
        }
        if (destination != null) {
            try { DocumentsContract.deleteDocument(getContext().getContentResolver(), destination); }
            catch (Exception ignored) { }
        }
        output = null;
        destination = null;
        id = null;
    }
}
