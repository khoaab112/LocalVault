package vault.sync;

import android.app.*;
import android.content.*;
import android.net.Uri;
import android.os.Build;
import android.provider.DocumentsContract;
import android.provider.DocumentsContract.Document;
import java.io.*;
import java.nio.charset.StandardCharsets;
import java.security.*;
import java.security.spec.X509EncodedKeySpec;
import java.util.*;
import org.json.*;

/** All protocol transitions run on the service's single mailbox executor. */
final class UsbChannel {
    record Request(String session,String digest,String computer,PublicKey encryptionKey,long expires) {
        String prompt(){return "Máy tính "+computer+" muốn kết nối qua USB để sao lưu các album bạn chọn";}
    }
    private final SyncService service;
    private final SharedPreferences prefs;
    private final DeviceIdentity identity;
    private final UsbDescriptor descriptor;
    private final NotificationManager notices;
    private final Set<String> consumed=new HashSet<>();
    private String challenge,phase,command;
    private Request active;
    private JSONArray albums;
    private boolean changed=true;
    private volatile boolean attached;
    private volatile long generation;
    private long observed=-1;
    static volatile Request pending;
    static volatile String session="";
    static volatile String connectingPc="",lastKind="";
    static volatile long connectingSince;
    static volatile UsbChannel instance;
    static volatile String status="Chờ kết nối";
    boolean isAttached(){return attached;}
    static boolean isCableAttached(){var c=instance;return c!=null&&c.attached;}
    private final BroadcastReceiver cable=new BroadcastReceiver(){
        public void onReceive(Context context,Intent intent){
            boolean connected=intent.getBooleanExtra("connected",false);
            if(!connected || !attached){
                generation++;
                pending=null;
                session="";
                connectingPc="";
                lastKind="";
                connectingSince=0;
                notices.cancel(3);
            }
            attached=connected;
            if(connected && !service.receipts.isShutdown())service.receipts.execute(service::refreshUsb);
        }
    };

    UsbChannel(SyncService service,SharedPreferences prefs,DeviceIdentity identity){
        this.service=service;
        this.prefs=prefs;
        this.identity=identity;
        descriptor=new UsbDescriptor(service.getContentResolver());
        notices=service.getSystemService(NotificationManager.class);
        notices.createNotificationChannel(new NotificationChannel("usb","Yêu cầu kết nối USB",NotificationManager.IMPORTANCE_HIGH));
        instance=this;
        var filter=new IntentFilter("android.hardware.usb.action.USB_STATE");
        if(Build.VERSION.SDK_INT>=33)service.registerReceiver(cable,filter,Context.RECEIVER_NOT_EXPORTED);
        else service.registerReceiver(cable,filter);
    }

    void close(){
        service.unregisterReceiver(cable);
        generation++;
        if(instance==this){instance=null;pending=null;session="";connectingPc="";lastKind="";connectingSince=0;notices.cancel(3);}
    }

    private void reset(){
        challenge=UUID.randomUUID().toString().replace("-","");
        phase="hello";
        active=pending=null;
        albums=null;
        session="";
        connectingPc="";
        lastKind="";
        connectingSince=0;
        UsbProgress.seen=0;
        UsbProgress.current=null;
        consumed.clear();
        received.clear();
        notices.cancel(3);
        status="Chờ kết nối";
        changed=true;
    }

    static synchronized void forget(SharedPreferences prefs){
        prefs.edit().remove("usbTrusted").remove("usbPc").remove("usbPending").remove("usbLast")
            .putBoolean("usbForgotten",true).apply();
        var channel=instance;
        if(channel!=null){
            channel.generation++;
            pending=null;
            session="";
            connectingPc="";
            lastKind="";
            connectingSince=0;
            channel.notices.cancel(3);
        }
    }

    static void answer(Request r,boolean allow){
        var channel=instance;
        if(channel==null || r==null)return;
        channel.service.receipts.execute(()->{
            if(r!=pending || channel.observed!=channel.generation || System.currentTimeMillis()>=r.expires())return;
            channel.phase=allow?"accepted":"denied";
            pending=null;
            if(!allow){
                connectingPc="";
                lastKind="";
                connectingSince=0;
            }else{
                status="Đang kết nối tới "+r.computer()+"…";
            }
            channel.notices.cancel(3);
            channel.changed=true;
            channel.service.refreshUsb();
        });
    }

    private void receive(JSONObject envelope,String name) throws Exception {
        byte[] key=Base64.getDecoder().decode(envelope.getString("publicKey"));
        byte[] payload=Base64.getDecoder().decode(envelope.getString("payload"));
        Signature verifier=Signature.getInstance("SHA256withECDSA");
        verifier.initVerify(KeyFactory.getInstance("EC").generatePublic(new X509EncodedKeySpec(key)));
        verifier.update(payload);
        if(!verifier.verify(Base64.getDecoder().decode(envelope.getString("signature"))))throw new SignatureException();
        JSONObject data=new JSONObject(new String(payload,StandardCharsets.UTF_8));
        long expires=data.getLong("expires"),now=System.currentTimeMillis();
        if(!name.equals(data.getString("name")))throw new SignatureException();
        if(!identity.installation().equals(data.getString("installation")) ||
            !descriptor.digest().equals(data.getString("phone")))return;
        if((expires<=now && !"cancel".equals(data.optString("kind"))) || expires>now+105000 ||
            !challenge.equals(data.getString("challenge")) || !attached || observed!=generation)return;
        String digest=Lan.hex(MessageDigest.getInstance("SHA-256").digest(key));
        String id=data.getString("session"),kind=data.getString("kind");
        if(!id.matches("[a-f0-9]{32}"))return;
        if(kind.equals("cancel")){
            consumed.add(id);
            if(active!=null && active.session().equals(id) && active.digest().equals(digest))reset();
            return;
        }
        if(kind.equals("confirm")){
            if(!"accepted".equals(phase) || active==null || !active.session().equals(id) ||
               !active.digest().equals(digest) || expires!=active.expires() || observed!=generation)return;
            synchronized(UsbChannel.class){
                if(observed!=generation || !attached || instance!=this)return;
                var edit=prefs.edit();
                if(!digest.equals(prefs.getString("usbTrusted","")))edit.remove("usbPending").remove("usbConfig").remove("usbLast");
                edit.putString("usbTrusted",digest).putString("usbPc",active.computer()).remove("usbForgotten").apply();
                session=id;
                connectingPc="";
            }
            phase="permission";
            status="USB đã kết nối";
            changed=true;
            return;
        }
        if(pending!=null || "accepted".equals(phase) || consumed.contains(id) || consumed.size()>=128)return;
        if(!session.isEmpty() && !digest.equals(active.digest()))return;
        boolean resume=kind.equals("resume");
        boolean restore=kind.equals("restore") && !prefs.contains("usbTrusted") && !prefs.getBoolean("usbForgotten",false);
        if(!resume && !restore && !kind.equals("pair") && !kind.equals("restore"))return;
        if(resume && !digest.equals(prefs.getString("usbTrusted","")))return;
        var encryptionKey=KeyFactory.getInstance("RSA").generatePublic(new X509EncodedKeySpec(
            Base64.getDecoder().decode(data.getString("encryptionKey"))));
        String pc=data.getString("computer");
        if(pc.isEmpty() || pc.length()>100 || pc.matches(".*[\\p{Cntrl}\\u202a-\\u202e\\u2066-\\u2069].*"))return;
        consumed.add(id);
        active=new Request(id,digest,pc,encryptionKey,expires);
        albums=null;
        session="";
        connectingPc=pc;
        lastKind=resume?"resume":restore?"restore":"pair";
        connectingSince=android.os.SystemClock.elapsedRealtime();
        status="Đang kết nối tới "+pc+"…";
        changed=true;
        boolean autoAccept=resume || restore;
        phase=autoAccept?"accepted":"waiting";
        if(!autoAccept){
            pending=active;
            if(!SyncService.visible && notices.areNotificationsEnabled())
                notices.notify(3,new Notification.Builder(service,"usb").setSmallIcon(android.R.drawable.stat_sys_upload)
                    .setContentTitle("LocalVault Sync · USB").setContentText(active.prompt())
                    .setStyle(new Notification.BigTextStyle().bigText(active.prompt()))
                    .setContentIntent(PendingIntent.getActivity(service,3,new Intent(service,MainActivity.class)
                        .addFlags(Intent.FLAG_ACTIVITY_SINGLE_TOP),PendingIntent.FLAG_IMMUTABLE))
                    .setTimeoutAfter(expires-now).setAutoCancel(true).build());
        }
    }

    // Shell may still be checking an MTP upload after SAF makes it visible.
    // Re-verify the signed file on a later poll before deleting it.
    private final Map<Uri,Long> received=new HashMap<>();
    private void read(Uri tree) throws Exception {
        var resolver=service.getContentResolver();
        Uri children=DocumentsContract.buildChildDocumentsUriUsingTree(tree,UsbProgress.TREE);
        try(var c=resolver.query(children,new String[]{Document.COLUMN_DOCUMENT_ID,Document.COLUMN_DISPLAY_NAME},null,null,null)){
            if(c==null)throw new IOException();
            int limit=256;
            while(limit-->0 && c.moveToNext()){
                String name=c.getString(1);
                if(name==null || !name.matches("lv-request-[a-f0-9]{32}[.]json") ||
                    !(UsbProgress.TREE+"/"+name).equals(c.getString(0)))continue;
                Uri uri=DocumentsContract.buildDocumentUriUsingTree(tree,c.getString(0));
                try(InputStream in=resolver.openInputStream(uri)){
                    byte[] bytes=new byte[4097];
                    int len=0,n;
                    while(len<bytes.length && (n=in.read(bytes,len,bytes.length-len))>0)len+=n;
                    if(len==bytes.length)continue;
                    receive(new JSONObject(new String(bytes,0,len,StandardCharsets.UTF_8)),name);
                }catch(Exception partial){continue;}
                long now=android.os.SystemClock.elapsedRealtime();
                if(now-received.computeIfAbsent(uri,k->now)>=10000){
                    try{DocumentsContract.deleteDocument(resolver,uri);received.remove(uri);}catch(Exception ignored){}
                }
            }
        }
    }

    void acknowledge() throws Exception {
        if(observed!=generation || session.isEmpty())return;
        var config=new JSONObject(prefs.getString("usbConfig","{}"));
        if(session.equals(config.optString("receiptSession")) && config.optBoolean("paused"))
            descriptor.acknowledge(prefs,config.getInt("revision"),session);
    }

    private String lastTree;
    private boolean cleanedStaleUsb;
    private void cleanupStaleUsbFiles(Uri tree){
        if(cleanedStaleUsb || !UsbProgress.validTree(tree))return;
        cleanedStaleUsb=true;
        try{
            var resolver=service.getContentResolver();
            Uri children=DocumentsContract.buildChildDocumentsUriUsingTree(tree,UsbProgress.TREE);
            long cutoff=System.currentTimeMillis()-10*60_000L;
            try(var c=resolver.query(children,new String[]{Document.COLUMN_DOCUMENT_ID,Document.COLUMN_DISPLAY_NAME,Document.COLUMN_LAST_MODIFIED},null,null,null)){
                if(c==null)return;
                while(c.moveToNext()){
                    String docId=c.getString(0);
                    String name=c.getString(1);
                    long mod=c.getLong(2);
                    if(name==null || !(UsbProgress.TREE+"/"+name).equals(docId))continue;
                    boolean oneTimeProbe=name.startsWith("usb-control-probe-")||name.startsWith("usb-control-reply-");
                    boolean staleProtocol=(name.startsWith("lv-request-")||name.startsWith("lv-progress-")
                        ||name.startsWith("lv-dl-ack-")||name.startsWith("lv-dl-")) && mod>0 && mod<cutoff;
                    if(oneTimeProbe || staleProtocol){
                        try{DocumentsContract.deleteDocument(resolver,DocumentsContract.buildDocumentUriUsingTree(tree,docId));}
                        catch(Exception ignored){}
                    }
                }
            }
        }catch(Exception ignored){}
    }
    void tick() throws Exception {
        String tree=prefs.getString("usbTree","");
        boolean treeChanged=!tree.equals(lastTree);
        if(observed!=generation || treeChanged){
            observed=generation;
            lastTree=tree;
            reset();
        }
        if(!tree.isEmpty() && !cleanedStaleUsb){
            try{cleanupStaleUsbFiles(Uri.parse(tree));}catch(Exception ignored){}
        }
        if(!attached && session.isEmpty() && !changed && !treeChanged)return;
        if(!tree.isEmpty() && (attached || treeChanged) && service.getContentResolver().getPersistedUriPermissions().stream()
            .noneMatch(p->p.getUri().toString().equals(tree) && p.isReadPermission() && p.isWritePermission())){
            prefs.edit().remove("usbTree").apply();
            reset();
        }else if(!tree.isEmpty() && attached){
            try{read(Uri.parse(tree));}
            catch(SecurityException lost){prefs.edit().remove("usbTree").apply();reset();}
        }
        if(active!=null && session.isEmpty() && System.currentTimeMillis()>=active.expires())reset();
        if(observed!=generation)return;
        if(!session.isEmpty()){
            boolean needsCharge=prefs.getBoolean("charging",false) &&
                !service.getSystemService(android.os.BatteryManager.class).isCharging();
            if(!SyncService.allowed(service) || needsCharge){
                if(albums!=null){albums=null;changed=true;}
                String next=needsCharge?"charging":"permission";
                if(!phase.equals(next))changed=true;
                phase=next;
                status=needsCharge?"Chờ cắm sạc":"Cấp quyền đọc ảnh và video";
            }else if(albums==null){
                status="USB đã kết nối";
                var folders=new LinkedHashMap<String,List<SyncService.Item>>();
                albums=service.catalog(folders);
                service.refreshCovers(folders);
                for(int i=0;i<albums.length();i++){
                    var album=albums.getJSONObject(i);
                    var entries=new ArrayList<String>();
                    for(var item:folders.get(album.getString("id"))){
                        var meta=item.meta();
                        entries.add(Base64.getEncoder().encodeToString(meta.getString("name").getBytes(StandardCharsets.UTF_8))
                            +":"+meta.getLong("size"));
                    }
                    Collections.sort(entries);
                    var digest=MessageDigest.getInstance("SHA-256");
                    for(String entry:entries) digest.update((entry+"\n").getBytes(StandardCharsets.UTF_8));
                    album.put("inventoryDigest",Lan.hex(digest.digest()));
                }
                phase="ready";
                changed=true;
            }
            String next=prefs.getString("usbPending","");
            if(!next.equals(command)){command=next;changed=true;}
        }
        if(changed && observed==generation){
            descriptor.publish(identity.json(),prefs,challenge,phase,active,albums);
            changed=false;
        }
    }
}
