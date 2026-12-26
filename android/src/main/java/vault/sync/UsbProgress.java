package vault.sync;

import android.content.*;
import android.database.Cursor;
import android.net.Uri;
import android.os.SystemClock;
import android.provider.DocumentsContract;
import android.provider.DocumentsContract.Document;
import java.io.*;
import java.security.*;
import java.security.spec.X509EncodedKeySpec;
import java.util.*;
import org.json.JSONArray;
import org.json.JSONObject;

/** Progress is display-only. Only signed, pinned PC receipts can update the UI. */
final class UsbProgress {
    static final String TREE="primary:Download/LocalVault";
    static volatile SyncService.Transfer current;
    static volatile String message="",albumId="";
    static volatile long seen;
    private static long started;
    static boolean recent(){return seen>0 && SystemClock.elapsedRealtime()-seen<16000;}
    static boolean validTree(Uri tree){
        return tree!=null && "content".equals(tree.getScheme()) &&
            "com.android.externalstorage.documents".equals(tree.getAuthority()) &&
            DocumentsContract.isTreeUri(tree) && TREE.equals(DocumentsContract.getTreeDocumentId(tree));
    }
    static String remainingSummary(JSONObject config) {
        if(config==null)return "";
        JSONArray albums=config.optJSONArray("albums");
        JSONObject stats=config.optJSONObject("remaining");
        if(albums==null||stats==null)return "";
        int sum=0;boolean estimate=false,any=false;
        for(int i=0;i<albums.length();i++){
            JSONObject a=albums.optJSONObject(i);
            if(a==null||!a.optBoolean("selected"))continue;
            JSONObject n=stats.optJSONObject(a.optString("id"));
            if(n==null)return "";
            if(n.optBoolean("mismatch"))return "Cần đối chiếu lại";
            any=true;sum+=n.optInt("count");estimate|=n.optBoolean("estimated");
        }
        if(any && sum==0)return "Đã sao lưu toàn bộ";
        return any?String.format(Locale.forLanguageTag("vi-VN"),"Còn "+(estimate?"≈ ":"")+"%,d tệp",sum):"";
    }
    static String idleStatus(SharedPreferences prefs) {
        try{
            JSONObject config=new JSONObject(prefs.getString("usbConfig","{}"));
            if(config.optBoolean("paused")){
                String rem=remainingSummary(config);
                return rem.isEmpty()?"Đã tạm dừng sao lưu USB":"Đã tạm dừng sao lưu USB · "+rem;
            }
            String mode=config.optString("backupState");
            if("Complete".equals(mode)||"Unchanged".equals(mode))return "Đã sao lưu hoàn thành";
            if("Review".equals(mode))return "USB · Có thư mục cần đối chiếu";
        }catch(Exception ignored){}
        return "USB đã kết nối";
    }
    static synchronized void show(JSONObject progress,String state) { show(progress,state,null); }
    static synchronized void show(JSONObject progress,String state,JSONObject config) {
        boolean active="running".equals(state);
        int done=Math.max(0,progress.optInt("done"));
        int count=Math.max(done,progress.optInt("count"));
        int left=Math.max(0,count-done);
        double speed=Math.max(0,progress.optDouble("speed",0));
        if(current==null || !recent()) started=System.currentTimeMillis();
        current=active ? new SyncService.Transfer(done,count,Math.max(0,progress.optLong("sent")),
            left,(int)(100d*done/Math.max(1,count)),speed,albumId,started) : null;
        String rem=remainingSummary(config);
        message=switch(state){
            case "running" -> count==0?"USB · Đang đối chiếu":
                String.format(Locale.forLanguageTag("vi-VN"),"Đang sao lưu USB · Còn %,d tệp (%,d/%,d)",left,done,count)
                +(speed>0?String.format(Locale.getDefault()," · %.1f MB/s",speed/1048576d):"");
            case "paused" -> rem.isEmpty()?"Đã tạm dừng sao lưu USB":"Đã tạm dừng sao lưu USB · "+rem;
            case "complete" -> "Đã hoàn tất USB · "+done+" tệp đã xử lý";
            case "check" -> "USB · Có thư mục cần đối chiếu";
            default -> rem.isEmpty()?"USB · Đã dừng":"USB · Đã dừng · "+rem;
        };
        seen=SystemClock.elapsedRealtime();
    }

    static void read(Context context,SharedPreferences prefs,String installation) throws Exception {
        Uri tree=Uri.parse(prefs.getString("usbTree",""));
        if(!validTree(tree))return;
        ContentResolver resolver=context.getContentResolver();
        Uri children=DocumentsContract.buildChildDocumentsUriUsingTree(tree,TREE);
        ArrayList<Uri> receipts=new ArrayList<>();
        JSONObject latest=null;
        long last=prefs.getLong("usbLast",0);
        try(Cursor c=resolver.query(children,new String[]{Document.COLUMN_DOCUMENT_ID,Document.COLUMN_DISPLAY_NAME,Document.COLUMN_SIZE},null,null,null)){
            if(c==null)return;
            int remaining=256;
            while(remaining-->0 && c.moveToNext()){
                String name=c.getString(1);
                if(name==null||!name.matches("lv-progress-[a-f0-9]{32}[.]json")||!c.getString(0).equals(TREE+"/"+name)||c.getLong(2)>131072)continue;
                Uri uri=DocumentsContract.buildDocumentUriUsingTree(tree,c.getString(0));
                try(InputStream in=resolver.openInputStream(uri)){
                    if(in==null)continue;
                    byte[] buf=new byte[131073];int len=0,n;
                    while(len<buf.length&&(n=in.read(buf,len,buf.length-len))>0)len+=n;
                    if(len>131072)continue;
                    JSONObject envelope=new JSONObject(new String(buf,0,len,"UTF-8"));
                    byte[] key=Base64.getDecoder().decode(envelope.getString("publicKey"));
                    byte[] payload=Base64.getDecoder().decode(envelope.getString("payload"));
                    Signature verifier=Signature.getInstance("SHA256withECDSA");
                    verifier.initVerify(KeyFactory.getInstance("EC").generatePublic(new X509EncodedKeySpec(key)));
                    verifier.update(payload);
                    if(!verifier.verify(Base64.getDecoder().decode(envelope.getString("signature"))))continue;
                    JSONObject data=new JSONObject(new String(payload,"UTF-8"));
                    if(!name.equals(data.getString("name")))continue;
                    long time=data.getLong("time"),now=System.currentTimeMillis();
                    if(!installation.equals(data.getString("installation"))){
                        if(now-time>=15000)receipts.add(uri);
                        continue;
                    }
                    String digest=Lan.hex(MessageDigest.getInstance("SHA-256").digest(key));
                    if(!digest.equals(prefs.getString("usbTrusted","")))continue;
                    if(now-time>=10000)receipts.add(uri);
                    if(UsbChannel.session.isEmpty() || !UsbChannel.session.equals(data.optString("session")))continue;
                    if(time>last && time>now-16000 && time<now+15000){
                        latest=data;last=time;
                    }
                }catch(Exception ignored){ /* Partial or foreign file. */ }
            }
        }
        if(latest!=null){
            JSONObject config=new JSONObject(prefs.getString("usbConfig","{}"));
            if(latest.has("flags") && latest.optString("catalogId").equals(config.optString("catalogId","-"))){
                var albums=config.getJSONArray("albums");
                byte[] flags=Base64.getDecoder().decode(latest.getString("flags"));
                if(flags.length!=(albums.length()+7)/8)return;
                for(int i=0;i<albums.length();i++)
                    albums.getJSONObject(i).put("selected",(flags[i/8]&(1<<(i%8)))!=0);
                var counts=latest.optJSONArray("pendingCounts");
                if(counts!=null && counts.length()==albums.length()){
                    JSONObject stats=new JSONObject();
                    for(int i=0;i<counts.length();i++){
                        int n=counts.getInt(i);
                        stats.put(albums.getJSONObject(i).getString("id"),new JSONObject()
                            .put("count",n<0?~n:n).put("estimated",n<0));
                    }
                    var mismatches=latest.optJSONArray("mismatches");
                    if(mismatches!=null)for(int i=0;i<mismatches.length();i++)
                        stats.getJSONObject(albums.getJSONObject(mismatches.getInt(i)).getString("id")).put("mismatch",true);
                    config.put("remaining",stats);
                }
                int index=latest.optInt("album",-1);
                albumId=index>=0&&index<albums.length()?albums.getJSONObject(index).getString("id"):"";
                int revision=latest.getInt("revision");
                long ack=latest.getLong("ack");
                config.put("receiptSession",latest.getString("session")).put("backupState",latest.optString("backupState")).put("revision",revision).put("paused",latest.getBoolean("paused")).put("ack",ack);
                var update=prefs.edit().putString("usbConfig",config.toString());
                synchronized(prefs){
                String pending=prefs.getString("usbPending",null);
                if(pending!=null){
                    JSONObject edit=new JSONObject(pending);
                    if(ack>=edit.getLong("seq"))update.remove("usbPending").remove("usbError");
                    else if(revision!=edit.getInt("revision") && !(edit.optLong("cancelSequence",-1)==ack && edit.optBoolean("paused") && revision==edit.getInt("revision")+1))
                        update.remove("usbPending").putString("usbError","PC đã thay đổi lựa chọn. Kiểm tra và lưu lại.");
                }
                update.apply();
                }
            }
            String state=latest.getString("state");
            if(!"config".equals(state))show(latest.getJSONObject("progress"),state,config);
            else if(latest.optBoolean("paused"))show(new JSONObject(),"paused",config);
            else if(current!=null && !"Running".equals(latest.optString("backupState"))){
                String mode=latest.optString("backupState");
                if("Complete".equals(mode)||"Unchanged".equals(mode))show(latest.getJSONObject("progress"),"complete",config);
                else if("Review".equals(mode))show(new JSONObject(),"check",config);
                else show(new JSONObject(),"stopped",config);
            }
            prefs.edit().putLong("usbLast",last).apply();
        }
        // Only receipts signed by the approved PC for this installation and exact filename.
        for(Uri receipt:receipts)try{DocumentsContract.deleteDocument(resolver,receipt);}catch(Exception ignored){}
    }
}
