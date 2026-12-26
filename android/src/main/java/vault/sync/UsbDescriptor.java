package vault.sync;

import android.content.ContentResolver;
import android.content.ContentValues;
import android.net.Uri;
import android.os.Build;
import android.provider.MediaStore;
import java.io.OutputStream;
import java.nio.charset.StandardCharsets;
import java.security.KeyPair;
import java.security.KeyPairGenerator;
import java.security.KeyStore;
import java.security.PrivateKey;
import java.security.Signature;
import java.util.Base64;
import java.util.UUID;
import org.json.JSONArray;
import org.json.JSONObject;

/** Publishes only a signed, public USB identity/catalog marker. It never contains the LAN bearer token. */
final class UsbDescriptor {
    private static final String ALIAS = "localvault.usb.identity";
    private static final String FILE = "usb-link.json";
    private static final String RELATIVE_PATH = "Download/LocalVault/";
    private final ContentResolver resolver;

    UsbDescriptor(ContentResolver resolver) { this.resolver = resolver; }

    private synchronized KeyPair keyPair() throws Exception {
        KeyStore ks = KeyStore.getInstance("AndroidKeyStore");
        ks.load(null);
        if (!ks.containsAlias(ALIAS)) {
            KeyPairGenerator gen = KeyPairGenerator.getInstance("EC", "AndroidKeyStore");
            gen.initialize(new android.security.keystore.KeyGenParameterSpec.Builder(ALIAS,
                android.security.keystore.KeyProperties.PURPOSE_SIGN)
                .setDigests(android.security.keystore.KeyProperties.DIGEST_SHA256).build());
            gen.generateKeyPair();
        }
        PrivateKey privateKey = (PrivateKey) ks.getKey(ALIAS, null);
        return new KeyPair(ks.getCertificate(ALIAS).getPublicKey(), privateKey);
    }

    String digest() throws Exception {
        return Lan.hex(java.security.MessageDigest.getInstance("SHA-256").digest(keyPair().getPublic().getEncoded()));
    }

    private byte[] sign(JSONObject payload) throws Exception {
        KeyPair pair=keyPair();
        payload.put("version",1).put("publicKey",Base64.getEncoder().encodeToString(pair.getPublic().getEncoded()));
        Signature signer=Signature.getInstance("SHA256withECDSA");
        signer.initSign(pair.getPrivate());
        byte[] bytes=payload.toString().getBytes(StandardCharsets.UTF_8);
        signer.update(bytes);
        return new JSONObject().put("version",1).put("payload",Base64.getEncoder().encodeToString(bytes))
            .put("signature",Base64.getEncoder().encodeToString(signer.sign())).toString().getBytes(StandardCharsets.UTF_8);
    }

    private JSONObject currentMarker;

    void acknowledge(android.content.SharedPreferences prefs,int revision,String session) throws Exception {
        if(currentMarker==null || session.isEmpty() || !session.equals(currentMarker.optString("session")) ||
            currentMarker.optInt("receivedRevision")==revision)return;
        var next=new JSONObject(currentMarker.toString()).put("receivedRevision",revision);
        write(sign(next),prefs);
        currentMarker=next;
    }

    void publish(JSONObject identity, android.content.SharedPreferences prefs, String challenge,
                 String phase, UsbChannel.Request request, JSONArray albums) throws Exception {
        JSONObject marker=identity.put("challenge",challenge).put("phase",phase)
            .put("publishedAt",System.currentTimeMillis())
            .put("progressMailbox",prefs.contains("usbTree")).put("catalog",new JSONArray())
            .put("trustedPc",prefs.getString("usbTrusted",null))
            .put("targetPc",request==null?prefs.getString("usbTrusted",null):request.digest())
            .put("session",request==null?null:request.session());
        if(albums!=null){
            JSONObject inner=new JSONObject(marker.toString());
            configure(inner,albums,prefs);
            // Only this session's PC can recover a catalog left behind by a killed service.
            var generator=javax.crypto.KeyGenerator.getInstance("AES");
            generator.init(256);
            var key=generator.generateKey();
            var aes=javax.crypto.Cipher.getInstance("AES/GCM/NoPadding");
            aes.init(javax.crypto.Cipher.ENCRYPT_MODE,key);
            byte[] data=aes.doFinal(sign(inner));
            byte[] sealed=java.nio.ByteBuffer.allocate(12+data.length).put(aes.getIV()).put(data).array();
            var rsa=javax.crypto.Cipher.getInstance("RSA/ECB/OAEPPadding");
            rsa.init(javax.crypto.Cipher.ENCRYPT_MODE,request.encryptionKey(),new javax.crypto.spec.OAEPParameterSpec(
                "SHA-256","MGF1",java.security.spec.MGF1ParameterSpec.SHA256,javax.crypto.spec.PSource.PSpecified.DEFAULT));
            marker.put("wrappedKey",Base64.getEncoder().encodeToString(rsa.doFinal(key.getEncoded())))
                .put("ciphertext",Base64.getEncoder().encodeToString(sealed));
        }
        byte[] encoded=sign(marker);
        if(encoded.length>1048576)throw new IllegalStateException("USB catalog too large");
        write(encoded,prefs);
        currentMarker=marker;
    }

    private void configure(JSONObject payload,JSONArray albums,android.content.SharedPreferences prefs) throws Exception {
        String catalogId=UUID.randomUUID().toString().replace("-","");
        JSONObject old=new JSONObject(prefs.getString("usbConfig","{}"));
        JSONArray previous=old.optJSONArray("albums");
        java.util.HashSet<String> selected=new java.util.HashSet<>();
        if(previous!=null)for(int i=0;i<previous.length();i++){
            JSONObject row=previous.getJSONObject(i);
            if(row.optBoolean("selected"))selected.add(row.getString("id"));
        }
        JSONArray local=new JSONArray(albums.toString());
        for(int i=0;i<local.length();i++){
            JSONObject row=local.getJSONObject(i);
            row.put("selected",selected.contains(row.getString("id")));
        }
        JSONObject config=old.put("albums",local).put("catalogId",catalogId)
            .put("id","usb-"+payload.getString("installation"));
        prefs.edit().putString("usbConfig",config.toString()).apply();
        JSONArray published=new JSONArray(albums.toString());
        JSONObject inventory=new JSONObject();
        for(int i=0;i<albums.length();i++){
            JSONObject album=published.getJSONObject(i);
            inventory.put(album.getString("id"),album.remove("inventoryDigest"));
        }
        payload.put("catalogId",catalogId).put("catalog",published).put("inventory",inventory);
        if(prefs.contains("usbTrusted")){
            String pending=prefs.getString("usbPending",null);
            if(pending!=null){
                JSONObject command=new JSONObject(pending);
                payload.put("cancelSequence",command.optLong("cancelSequence")).put("controlSequence",command.getLong("seq"))
                    .put("baseRevision",command.getInt("revision"))
                    .put("paused",command.getBoolean("paused"))
                    .put("selections",command.getJSONObject("selections"));
            }
        }
    }

    private void write(byte[] data,android.content.SharedPreferences prefs) throws Exception {
        Uri tree=Uri.parse(prefs.getString("usbTree",""));
        if(UsbProgress.validTree(tree)){
            cleanDuplicates(tree);
            var marker=android.provider.DocumentsContract.buildDocumentUriUsingTree(tree,UsbProgress.TREE+"/"+FILE);
            try(OutputStream out=resolver.openOutputStream(marker,"wt")){
                if(out==null)throw new java.io.IOException();
                out.write(data);
                return;
            }catch(java.io.FileNotFoundException absent){
                var parent=android.provider.DocumentsContract.buildDocumentUriUsingTree(tree,UsbProgress.TREE);
                var created=android.provider.DocumentsContract.createDocument(resolver,parent,"application/json",FILE);
                if(created!=null){
                    try(OutputStream out=resolver.openOutputStream(created,"wt")){
                        if(out==null)throw new java.io.IOException();
                        out.write(data);
                        return;
                    }
                }
            }
        }
        Uri collection = MediaStore.Downloads.getContentUri(MediaStore.VOLUME_EXTERNAL_PRIMARY);
        String savedUri = prefs.getString("usbMarkerUri", "");
        if (!savedUri.isEmpty()) {
            try (OutputStream out = resolver.openOutputStream(Uri.parse(savedUri), "wt")) {
                if (out != null) {
                    out.write(data);
                    return;
                }
            } catch (Exception stale) {
                prefs.edit().remove("usbMarkerUri").apply();
            }
        }
        Uri uri = findExisting(collection);
        if (uri == null) {
            ContentValues values = new ContentValues();
            values.put(MediaStore.Downloads.DISPLAY_NAME, FILE);
            values.put(MediaStore.Downloads.MIME_TYPE, "application/json");
            values.put(MediaStore.Downloads.RELATIVE_PATH, RELATIVE_PATH);
            uri = resolver.insert(collection, values);
        }
        if (uri == null) throw new IllegalStateException("Không thể tạo descriptor USB");
        prefs.edit().putString("usbMarkerUri", uri.toString()).apply();
        try (OutputStream out = resolver.openOutputStream(uri, "wt")) {
            if (out == null) throw new IllegalStateException("Không thể mở descriptor USB");
            out.write(data);
        }
    }

    private void cleanDuplicates(Uri tree) {
        Uri children=android.provider.DocumentsContract.buildChildDocumentsUriUsingTree(tree,UsbProgress.TREE);
        try(android.database.Cursor c=resolver.query(children,new String[]{
            android.provider.DocumentsContract.Document.COLUMN_DOCUMENT_ID,
            android.provider.DocumentsContract.Document.COLUMN_DISPLAY_NAME},null,null,null)){
            if(c==null)return;
            while(c.moveToNext()){
                String name=c.getString(1);
                if(name!=null && name.matches("usb-link \\(\\d+\\)\\.json")){
                    try{android.provider.DocumentsContract.deleteDocument(resolver,
                        android.provider.DocumentsContract.buildDocumentUriUsingTree(tree,c.getString(0)));}
                    catch(Exception ignored){}
                }
            }
        }catch(Exception ignored){}
    }

    private Uri findExisting(Uri collection) {
        String[] projection = {"_id"};
        try (android.database.Cursor cursor = resolver.query(collection, projection,
            MediaStore.Downloads.DISPLAY_NAME + " LIKE ? AND " + MediaStore.Downloads.RELATIVE_PATH + "=?",
            new String[]{"usb-link%.json", RELATIVE_PATH}, "_id DESC")) {
            if (cursor == null || !cursor.moveToFirst()) return null;
            return Uri.withAppendedPath(collection, Long.toString(cursor.getLong(0)));
        } catch (Exception ignored) { return null; }
    }
}
