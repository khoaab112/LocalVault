package vault.sync;

import android.app.*;
import android.content.*;
import android.database.*;
import android.net.*;
import android.net.wifi.WifiManager;
import android.os.*;
import android.provider.MediaStore;
import org.json.*;
import java.io.*;
import java.security.MessageDigest;
import java.util.*;
import java.util.concurrent.*;
import static android.Manifest.permission.*;
import static android.provider.MediaStore.MediaColumns.*;

public class SyncService extends Service {
    static volatile boolean visible,dirty;
    static volatile boolean viewerStreamingActive;
    record Transfer(int done,int count,long sent,int remaining,int percent,double speed,String album,long start){}
    static volatile Transfer transfer;
    static volatile long contact;
    static volatile Lan activeLan;
    static volatile JSONObject browsePermission;
    private String currentAlbum="";
    private int uploaded;
    static volatile String status="Chờ kết nối";
    static volatile String pairingMessage="";
    static volatile long pairingUntil;
    static volatile boolean pairing;
    private void pairingNotice(String message, boolean waiting){
        pairing=waiting;
        pairingMessage=message;
        pairingUntil=waiting?Long.MAX_VALUE:SystemClock.elapsedRealtime()+12000;
        new Handler(Looper.getMainLooper()).post(()->{
            if(visible)android.widget.Toast.makeText(this,message,android.widget.Toast.LENGTH_LONG).show();
        });
    }

    private void pair(String invite){
        try{
            JSONObject qr=new JSONObject(invite);
            if(!qr.getString("code").matches("[0-9A-F]{48}") || !qr.getString("pin").matches("[0-9A-F]{64}"))
                throw new JSONException("QR");
            status="Đã quét QR · Đang kết nối với PC";
            Lan other=new Lan(prefs,qr.getString("pin"));
            other.find(qr.getJSONArray("ips"));
            status="Đang chờ xác nhận từ máy chủ";
            pairingNotice(status,true);
            JSONObject paired=other.post("pair",identity.json().put("code",qr.getString("code")));
            String token=paired.getString("token"),pc=paired.getString("vault");
            if(!token.matches("[0-9A-F]{64}"))throw new IOException();
            String newPin=qr.getString("pin");
            boolean sameVault=newPin.equals(prefs.getString("pin",""));
            SharedPreferences.Editor edit=prefs.edit().putString("token",token).putString("vault",pc)
                .putString("pin",newPin).remove("config");
            if(!sameVault)edit.remove("scan");
            for(String k:prefs.getAll().keySet())if(k.startsWith("edit:"))edit.remove(k);
            if(!edit.commit())throw new IOException();
            lan=other;dirty=true;
            status="Đã ghép nối thành công với "+pc;
        }catch(JSONException e){status="Mã QR không hợp lệ. Hãy quét mã từ LocalVault.";}
        catch(SecurityException e){status="PC từ chối hoặc mã QR đã hết hạn. Hãy tạo mã mới.";}
        catch(java.net.SocketTimeoutException e){status="Hết thời gian chờ xác nhận. Hãy quét mã mới.";}
        catch(Exception e){status="Không thể ghép nối. Kiểm tra mạng LAN và thử lại.";}
        pairingNotice(status,false);
        history(status);
    }
    boolean hasEdits(){return prefs.getAll().keySet().stream().anyMatch(k->k.startsWith("edit:"));}
    static boolean allowed(Context c){
        return c.checkSelfPermission(ACCESS_MEDIA_LOCATION)==0 && (Build.VERSION.SDK_INT>=33?
            c.checkSelfPermission(READ_MEDIA_IMAGES)==0&&c.checkSelfPermission(READ_MEDIA_VIDEO)==0:
            c.checkSelfPermission(READ_EXTERNAL_STORAGE)==0);
    }
    private final ExecutorService worker=Executors.newSingleThreadExecutor();
    private final FolderCovers covers=new FolderCovers();
    private final ContentObserver observer=new ContentObserver(null){
        @Override public void onChange(boolean self){dirty=true;}
    };
    private SharedPreferences prefs;
    private DeviceIdentity identity;
    private Lan lan;
    private JSONObject config;
    private UsbChannel channel;
    private DownloadWorker downloader;
    private UsbDownloadReceiver usbDownloader;
    final ScheduledExecutorService receipts=Executors.newSingleThreadScheduledExecutor();
    private long notified;
    void refreshUsb(){
        try{
            channel.tick();
            if(UsbChannel.session.isEmpty()){
                if(UsbProgress.current!=null || notified!=0){
                    UsbProgress.current=null;
                    UsbProgress.seen=0;
                    notified=0;
                    getSystemService(NotificationManager.class).cancel(2);
                    if(foreground && transfer==null){count=0;done=0;progress(UsbChannel.status);}
                }
                return;
            }
            usbDownloader.tick();
            UsbProgress.read(this,prefs,identity.installation());
            channel.acknowledge();
            if(UsbProgress.recent() && UsbProgress.seen!=notified){
                notified=UsbProgress.seen;
                var t=UsbProgress.current;
                boolean usbRunning=t!=null;
                String title=usbRunning?"LocalVault Sync · Đang sao lưu USB":
                    UsbProgress.message.startsWith("Đã tạm dừng")?"LocalVault Sync · Đã tạm dừng":"LocalVault Sync · USB";
                if(foreground){
                    getSystemService(NotificationManager.class).cancel(2);
                    count=usbRunning?t.count():0;
                    done=usbRunning?t.done():0;
                    notifyState(title,UsbProgress.message,count,done,usbRunning,usbRunning&&count==0);
                }else{
                    Notification.Builder nb=new Notification.Builder(this,"sync").setSmallIcon(android.R.drawable.stat_sys_upload)
                        .setContentTitle(title).setContentText(UsbProgress.message)
                        .setVisibility(Notification.VISIBILITY_PUBLIC)
                        .setContentIntent(PendingIntent.getActivity(this,0,new Intent(this,MainActivity.class),PendingIntent.FLAG_IMMUTABLE))
                        .setOnlyAlertOnce(true).setTimeoutAfter(16000);
                    if(usbRunning)nb.setProgress(t.count(),t.done(),t.count()==0);
                    getSystemService(NotificationManager.class).notify(2,nb.build());
                }
            }else if(!UsbProgress.recent() && UsbProgress.current!=null){
                UsbProgress.current=null;
                notified=0;
                String idle=UsbProgress.idleStatus(prefs);
                if(foreground && transfer==null){
                    count=0;done=0;
                    String title=idle.startsWith("Đã tạm dừng")?"LocalVault Sync · Đã tạm dừng":"LocalVault Sync";
                    notifyState(title,idle,0,0,false,false);
                }else if(!foreground){
                    getSystemService(NotificationManager.class).cancel(2);
                }
            }
        }catch(Exception failure){
            UsbChannel.status="Chưa thể truy cập tệp";
            android.util.Log.w("LocalVault","USB: "+failure.getClass().getSimpleName());
        }
    }
    private boolean running;
    private volatile boolean foreground,queued;
    static volatile boolean backgroundBlocked;
    private static final long RETRY_WINDOW=10*60_000L;
    private long retryUntil;
    private int revision=-1;
    private long lastScan,lastReport,started,sent,total;
    private long hashMs,beginMs,chunkMs,chunks;
    private void perf(String state){
        if(!android.util.Log.isLoggable("LVPerf",android.util.Log.DEBUG))return;
        android.util.Log.d("LVPerf",String.format(Locale.ROOT,
            "%s done=%d/%d uploaded=%d errors=%d bytes=%d elapsed_ms=%d hash_ms=%d begin_ms=%d chunk_ms=%d chunks=%d",
            state,done,count,uploaded,errors,sent,SystemClock.elapsedRealtime()-started,hashMs,beginMs,chunkMs,chunks));
    }
    private int done,count,errors;
    private long speedWindowTime,speedWindowSent;
    private volatile boolean hasPendingBackup;
    private PowerManager.WakeLock wake;
    private WifiManager.WifiLock wifiLock;
    private HashIndexStore hashIndex;

    private void acquireLocks(){
        try{ if(wake!=null && !wake.isHeld()) wake.acquire(6*3600000L); }catch(Exception ignored){}
        try{ if(wifiLock!=null && !wifiLock.isHeld()) wifiLock.acquire(); }catch(Exception ignored){}
    }
    private void releaseLocks(){
        try{ if(wake!=null && wake.isHeld()) wake.release(); }catch(Exception ignored){}
        try{ if(wifiLock!=null && wifiLock.isHeld()) wifiLock.release(); }catch(Exception ignored){}
    }
    private byte[] buffer; // Lazy-allocated 4-8MB PC /chunk buffer; released when idle
    private byte[] uploadBuffer(){
        int want=Math.max(4*1024*1024,lan!=null?lan.chunkLimit:4*1024*1024);
        if(buffer==null||buffer.length!=want)buffer=new byte[want];
        return buffer;
    }
    private final ExecutorService prefetchExec=Executors.newSingleThreadExecutor();
    private record Prefetched(Item item,String hash,byte[] data,int len){}
    private final LinkedHashMap<String,List<Item>> folders=new LinkedHashMap<>();
    record Item(Uri uri,JSONObject meta){}
    @Override public IBinder onBind(Intent intent){return null;}
    public void onCreate(){
        super.onCreate();
        prefs=getSharedPreferences("vault",MODE_PRIVATE);
        identity=new DeviceIdentity(this);
        downloader=new DownloadWorker(this,prefs);
        usbDownloader=new UsbDownloadReceiver(this,prefs,downloader);
        channel=new UsbChannel(this,prefs,identity);
        receipts.scheduleWithFixedDelay(this::refreshUsb,300,1000,TimeUnit.MILLISECONDS);
        getSystemService(NotificationManager.class).createNotificationChannel(
            new NotificationChannel("sync","Sao lưu",NotificationManager.IMPORTANCE_LOW));
        wake=getSystemService(PowerManager.class).newWakeLock(PowerManager.PARTIAL_WAKE_LOCK,"LocalVault:Sync");
        wake.setReferenceCounted(false);
        hashIndex=new HashIndexStore(this);
        try{
            var wm=(WifiManager)getApplicationContext().getSystemService(Context.WIFI_SERVICE);
            if(wm!=null){
                wifiLock=wm.createWifiLock(WifiManager.WIFI_MODE_FULL_LOW_LATENCY,"LocalVault:WifiSync");
                wifiLock.setReferenceCounted(false);
            }
        }catch(Exception ignored){}
        getContentResolver().registerContentObserver(MediaStore.Files.getContentUri("external"),true,observer);
        prefetchExec.execute(()->{
            deleteRecursive(new File(getCacheDir(),"direct_vault"));
            downloader.cleanupStalePendingMedia();
        });
    }
    private static void deleteRecursive(File f){
        if(f==null||!f.exists())return;
        if(f.isDirectory()){
            File[] kids=f.listFiles();
            if(kids!=null)for(File k:kids)deleteRecursive(k);
        }
        //noinspection ResultOfMethodCallIgnored
        f.delete();
    }
    public synchronized int onStartCommand(Intent intent,int flags,int id){
        // Enter foreground while the Activity can still start a dataSync service.
        // A null intent is a system restart of an interrupted foreground service.
        if(prefs.contains("token")||prefs.contains("invite")||(prefs.contains("usbTree")&&UsbChannel.isCableAttached())){
            queued=true;
            if(!foreground)promote(intent==null?"Đang kết nối lại":status);
        }
        if(!running){running=true;worker.execute(this::loop);}
        if(prefs.contains("usbTree") && !receipts.isShutdown())receipts.execute(this::refreshUsb);
        return foreground?START_STICKY:START_NOT_STICKY;
    }
    @Override public void onTimeout(int startId,int type){
        history("Android đã giới hạn thời gian chạy nền. Mở ứng dụng để tiếp tục.");
        worker.shutdownNow();
        backgroundOff();
        stopSelf();
    }
    public void onDestroy(){
        channel.close();receipts.shutdownNow();prefetchExec.shutdownNow();transfer=null;contact=0;worker.shutdownNow();covers.close();getContentResolver().unregisterContentObserver(observer);backgroundOff();if(hashIndex!=null)try{hashIndex.close();}catch(Exception ignored){}super.onDestroy();
    }
    synchronized void backgroundOff(){
        releaseLocks();
        if(foreground)stopForeground(STOP_FOREGROUND_REMOVE);
        foreground=false;
    }
    Notification notification(String title,String text,int max,int current,boolean showProgress,boolean indeterminate){
        Notification.Builder builder=new Notification.Builder(this,"sync").setContentTitle(title)
            .setSmallIcon(android.R.drawable.stat_sys_upload).setContentText(text).setOngoing(true).setOnlyAlertOnce(true)
            .setVisibility(Notification.VISIBILITY_PUBLIC)
            .setContentIntent(PendingIntent.getActivity(this,0,new Intent(this,MainActivity.class),PendingIntent.FLAG_IMMUTABLE));
        if(showProgress)builder.setProgress(max,current,indeterminate);
        if(Build.VERSION.SDK_INT>=31)builder.setForegroundServiceBehavior(Notification.FOREGROUND_SERVICE_IMMEDIATE);
        return builder.build();
    }
    Notification notification(String text){
        return notification("LocalVault Sync",text,0,0,false,false);
    }
    synchronized void promote(String text){
        if(foreground||worker.isShutdown())return;
        try{
            startForeground(1,notification(text));
            foreground=true; backgroundBlocked=false;
        }catch(RuntimeException e){
            backgroundBlocked=true;
            android.util.Log.w("LocalVault","Không thể chạy nền",e);
        }
    }
    synchronized void notifyState(String title,String text,int max,int current,boolean showProgress,boolean indeterminate){
        status=text;
        if(foreground)getSystemService(NotificationManager.class).notify(1,notification(title,text,max,current,showProgress,indeterminate));
    }
    void notifyDownload(String title,String text,int max,int current,boolean showProgress,boolean indeterminate,boolean ongoing){
        Notification.Builder b=new Notification.Builder(this,"sync")
            .setContentTitle(title)
            .setContentText(text)
            .setSmallIcon(android.R.drawable.stat_sys_download)
            .setOngoing(ongoing)
            .setOnlyAlertOnce(true)
            .setVisibility(Notification.VISIBILITY_PUBLIC)
            .setContentIntent(PendingIntent.getActivity(this,1,new Intent(this,MainActivity.class),PendingIntent.FLAG_IMMUTABLE));
        if(showProgress)b.setProgress(max,current,indeterminate);
        getSystemService(NotificationManager.class).notify(3,b.build());
    }
    void cancelDownloadNotification(){
        getSystemService(NotificationManager.class).cancel(3);
    }
    synchronized void progress(String text){
        notifyState("LocalVault Sync",text,0,0,false,false);
    }
    static final Object eventLock=new Object();
    void event(String title,String type,int files,long bytes,int failures){
        try{
            synchronized(eventLock){
            JSONArray log=new JSONArray(prefs.getString("events","[]"));
            log.put(new JSONObject().put("uid",UUID.randomUUID().toString()).put("time",System.currentTimeMillis()).put("title",title)
                .put("type",type).put("files",files).put("bytes",bytes).put("errors",failures));
            if(log.length()>300)log.remove(0);
            prefs.edit().putString("events",log.toString()).apply();
            }
        }catch(JSONException ignored){}
    }
    void history(String text){
        event(text,text.startsWith("Đã ghép")?"info":"error",0,0,text.startsWith("Đã ghép")?0:1);
    }

    boolean keepRunning(){
        boolean dlActive=(DownloadWorker.currentJob!=null &&
            ("queued".equals(DownloadWorker.currentJob.optString("status")) || "running".equals(DownloadWorker.currentJob.optString("status"))))
            || prefs.getBoolean("hasPendingDownload",false);
        boolean usbActive=UsbChannel.isCableAttached() || !UsbChannel.session.isEmpty() || UsbProgress.recent();
        return queued||hasPendingBackup||dlActive||usbActive||prefs.getBoolean("background",false)||SystemClock.elapsedRealtime()<retryUntil;
    }
    private boolean localPreview;
    void refreshCovers(Map<String,List<Item>> source){
        if(allowed(this))covers.refresh(getContentResolver(),source,null);
    }
    private long bgBackoffMs=2500;
    void loop(){
        while(!worker.isShutdown() && (visible || foreground && keepRunning())){
            try{
                boolean hasPendingDl=prefs.getBoolean("hasPendingDownload",false);
                boolean wifiAllowed=visible || queued || hasPendingDl || prefs.getBoolean("background",false) ||
                    SystemClock.elapsedRealtime()<retryUntil;
                queued=false;
                if(!wifiAllowed){
                    Thread.sleep(2000);
                    continue;
                }
                if(hasPendingDl && !foreground)promote("Đang chờ kết nối PC để tiếp tục tải về");
                if(visible && prefs.getBoolean("background",false))promote(status);
                if(prefs.contains("invite")){
                    String invite=prefs.getString("invite","");
                    prefs.edit().remove("invite").apply();
                    covers.cancel();
                    pair(invite);
                }
                if(!localPreview && allowed(this) && (prefs.contains("config") || prefs.contains("usbConfig"))){
                    localPreview=true;
                    try{
                        catalog();
                        covers.refresh(getContentResolver(),folders,null);
                    }catch(Exception ignored){ folders.clear(); localPreview=false; }
                }
                if(!prefs.contains("token")){
                    if(visible || foreground && keepRunning()){
                        Thread.sleep(2000);
                        continue;
                    }
                    break;
                }
                if(lan==null){
                    if(!status.startsWith("Kiểm tra"))status="Đang tìm PC";
                    Lan pc=new Lan(prefs,prefs.getString("pin",""));
                    pc.find(null);lan=pc;activeLan=pc;dirty=true;
                }
                sync();
                retryUntil=0;
                bgBackoffMs=2500;
                if(hasEdits()||dirty&&!config.optBoolean("paused")&&!config.optBoolean("usbPreferred"))queued=true;
            }catch(InterruptedIOException e){
                if(transfer!=null)perf("interrupted");
                dirty=true;
                if(retryUntil==0)retryUntil=SystemClock.elapsedRealtime()+RETRY_WINDOW;
                if(e instanceof java.net.SocketTimeoutException){contact=0;lan=null;activeLan=null;status="Chờ kết nối";}
                if(!visible)bgBackoffMs=Math.min(30000,bgBackoffMs*2);
            }catch(Exception e){
                dirty=true;
                if(transfer!=null)perf(e.getClass().getSimpleName());
                if(retryUntil==0&&e instanceof IOException)retryUntil=SystemClock.elapsedRealtime()+RETRY_WINDOW;
                String msg=e instanceof SecurityException?e.getMessage():
                    e instanceof IOException&&e.getMessage()!=null&&e.getMessage().startsWith("Kiểm tra")?e.getMessage():"Đang tìm PC";
                if(!msg.equals(status)||!prefs.contains("token"))history(msg);
                if(transfer!=null)event("Gián đoạn khi sao lưu","pause",uploaded,sent,0);
                status=msg;contact=0;lan=null;activeLan=null;
                if(!visible)bgBackoffMs=Math.min(30000,bgBackoffMs*2);
            }finally{
                transfer=null;
                buffer=null;
                count=0;done=0;
                releaseLocks();
                synchronized(this){
                    if(!keepRunning())backgroundOff();
                    else if(!UsbProgress.recent()){
                        if(config!=null && config.optBoolean("paused")){
                            String rem=UsbProgress.remainingSummary(config);
                            String pauseMsg=rem.isEmpty()?"Đã tạm dừng":"Đã tạm dừng · "+rem;
                            notifyState("LocalVault Sync · Đã tạm dừng",pauseMsg,0,0,false,false);
                        }else if(status.startsWith("Đang sao lưu")){
                            progress("Chờ kết nối");
                        }else{
                            progress(status);
                        }
                    }
                }
            }
            boolean urgent=queued||dirty||hasEdits()||prefs.contains("dlControl");
            long pauseMs=urgent?200:(visible?1000:(lan==null?bgBackoffMs:12000));
            try{Thread.sleep(pauseMs);}catch(InterruptedException e){break;}
        }
        new Handler(Looper.getMainLooper()).post(()->{
            synchronized(SyncService.this){
                running=false;
                if((queued || (visible||foreground&&keepRunning()) && (prefs.contains("token")||prefs.contains("invite")))&&!worker.isShutdown())onStartCommand(null,0,0);
                else stopSelf();
            }
        });
    }

    void configure(JSONObject q)throws Exception{
        if(config!=null && config.optBoolean("paused"))q.put("receivedRevision",config.optInt("revision"));
        boolean usb=!UsbChannel.session.isEmpty();
        boolean wifi=contact>0&&SystemClock.elapsedRealtime()-contact<12000&&prefs.contains("token");
        String selected=prefs.getString("transport",usb?"USB":"Wi-Fi");
        if(selected.equals("Wi-Fi")&&usb&&wifi)q.put("wifiSession",UsbChannel.session);
        else q.put("wifiSession","");
        q.put("supportsDownload",true);
        q.put("receiveAllowed",DownloadWorker.isReceiveAllowed(prefs));
        long freeBytes=DownloadWorker.freeStorageBytes();
        if(freeBytes>=0)q.put("freeBytes",freeBytes);
        config=lan.post("config",q);contact=SystemClock.elapsedRealtime();
        activeLan=lan;
        JSONObject bp=config.optJSONObject("browsePermission");
        browsePermission=bp;
        if(bp!=null){
            int ver=bp.optInt("version",0);
            boolean enabled=bp.optBoolean("enabled",false);
            if(!enabled){
                LibraryCache.clear(this);
            }
            LibraryCache.ensureVersion(this,ver);
        }
        String pcName=config.optString("vaultName","");
        if(!pcName.isEmpty() && !pcName.equals(prefs.getString("vault",""))){
            prefs.edit().putString("vault",pcName).apply();
        }
        // Progress changes do not invalidate the folder grid or its draft.
        JSONObject stored=new JSONObject(config.toString());
        stored.remove("usbProgress");
        String raw=stored.toString();
        if(!raw.equals(prefs.getString("config","")))prefs.edit().putString("config",raw).apply();
    }
    void report(String text,boolean error)throws Exception{
        progress(text);
        configure(new JSONObject().put("status",text).put("error",error));
    }
    void sync()throws Exception{
        configure(new JSONObject().put("identity",identity.json()));
        // Handle PC -> Phone preflight and download tasks (independent of backup pause/folder state)
        downloader.processPendingControl(lan);
        downloader.flushPendingAcks(lan);
        String preflightId=config.optString("preflightId","");
        if(!preflightId.isEmpty()){
            downloader.handlePreflight(lan,preflightId);
        }
        JSONObject dlJob=config.optJSONObject("downloadJob");
        DownloadWorker.currentJob=dlJob;
        if(dlJob!=null){
            String dlStatus=dlJob.optString("status","");
            boolean usbPreferred=config.optBoolean("usbPreferred");
            if(("queued".equals(dlStatus)||"running".equals(dlStatus)) && !usbPreferred){
                String dlSource=dlJob.optString("source","pc");
                boolean phoneInit="browse".equals(dlSource)||"shared".equals(dlSource);
                if(phoneInit || DownloadWorker.isReceiveAllowed(prefs)){
                    if(visible)promote("Đang tải về điện thoại");
                    if(foreground)acquireLocks();
                }
                downloader.runDownloads(lan);
            }else if(!usbPreferred){
                DownloadWorker.live=new DownloadWorker.LiveState(
                    dlJob.optString("id"),dlStatus,
                    dlJob.optInt("completedItems")+dlJob.optInt("skippedItems"),
                    dlJob.optInt("totalItems"),dlJob.optInt("failedItems"),
                    dlJob.optLong("completedBytes"),dlJob.optLong("totalBytes"),
                    0,"",dlJob.optString("lastError",""));
            }
        }else if(UsbChannel.session.isEmpty()){
            DownloadWorker.live=null;
        }
        int original=config.getInt("revision");
        Map<String,?> edits=prefs.getAll();
        JSONObject selections=new JSONObject();
        for(Map.Entry<String,?> entry:edits.entrySet()){
            String key=entry.getKey();
            if(!key.startsWith("edit:"))continue;
            JSONObject edit=new JSONObject(entry.getValue().toString());
            if(lan.folderBatch&&edit.has("album")&&edit.getInt("revision")==original){
                selections.put(edit.getString("album"),edit.getBoolean("selected"));
                continue;
            }
            boolean cancelResume=key.equals("edit:pause")&&edit.optBoolean("cancelResume");
            edit.remove("cancelResume");
            if(key.equals("edit:pause")&&!entry.getValue().equals(prefs.getString(key,"")))continue;
            if(cancelResume||edit.getInt("revision")==original)edit.put("revision",config.getInt("revision"));
            configure(edit);
            if(cancelResume&&!config.optBoolean("paused"))return;
            if(key.equals("edit:pause")&&!entry.getValue().equals(prefs.getString(key,"")))return;
            if(entry.getValue().equals(prefs.getString(key,"")))prefs.edit().remove(key).apply();
            dirty=true;
        }
        if(selections.length()>0){
            configure(new JSONObject().put("revision",config.getInt("revision")).put("selections",selections));
            SharedPreferences.Editor clear=prefs.edit();
            for(Iterator<String> it=selections.keys();it.hasNext();){
                String key="edit:"+it.next();
                if(edits.get(key).equals(prefs.getString(key,"")))clear.remove(key);
            }
            clear.apply();dirty=true;
        }
        if (config.optBoolean("usbActive")) {
            JSONObject usb=config.optJSONObject("usbProgress");
            UsbProgress.show(usb==null?new JSONObject():usb,config.optBoolean("paused")?"paused":"running",config);
            var liveUsb=UsbProgress.current;
            boolean usbRunning=liveUsb!=null;
            count=usbRunning?liveUsb.count():0;
            done=usbRunning?liveUsb.done():0;
            String title=usbRunning?"LocalVault Sync · Đang sao lưu USB":"LocalVault Sync · Đã tạm dừng";
            if(visible)promote(UsbProgress.message);
            notifyState(title,UsbProgress.message,count,done,usbRunning,usbRunning&&count==0);
            dirty=true;
            return;
        }
        if(config.optBoolean("usbPreferred")){
            if(UsbProgress.current!=null){UsbProgress.current=null;count=0;done=0;}
            if(config.optBoolean("paused")){
                String rem=UsbProgress.remainingSummary(config);
                String msg=rem.isEmpty()?"Đã tạm dừng sao lưu USB":"Đã tạm dừng sao lưu USB · "+rem;
                notifyState("LocalVault Sync · Đã tạm dừng",msg,0,0,false,false);
            }else if(!UsbProgress.recent()){
                String mode=config.optString("backupState");
                if("Complete".equals(mode)||"Unchanged".equals(mode))progress("Đã sao lưu hoàn thành");
                else progress("USB đã kết nối");
            }
            dirty=true;
            return;
        }
        if (UsbProgress.current!=null && UsbProgress.recent() && !prefs.contains("usbTree")) {
            UsbProgress.seen=0;UsbProgress.current=null;
        }
        if(!allowed(this)){dirty=false;report("Thiếu quyền đọc ảnh, video hoặc vị trí gốc",true);return;}
        boolean paused=config.optBoolean("paused");
        boolean needsCharge=prefs.getBoolean("charging",false)&&!getSystemService(BatteryManager.class).isCharging();
        if(!dirty && !folders.isEmpty())covers.shareIfRequested(lan);
        if(!paused&&!needsCharge&&("Chờ cắm sạc".equals(status)||"Đã tạm dừng".equals(status)))dirty=true;
        boolean verify=prefs.getBoolean("verify",false)||config.optInt("scan")!=prefs.getInt("scan",0);
        if(!dirty&&!verify&&revision==config.getInt("revision")&&SystemClock.elapsedRealtime()-lastScan<120000)return;
        dirty=false;
        count=done=errors=0;
        if(!paused&&!needsCharge){
            if(visible)promote("Đang đối chiếu");
            if(foreground)acquireLocks();
        }
        report("Đang đối chiếu",false);
        JSONArray catalog=catalog();
        configure(new JSONObject().put("albums",catalog));
        revision=config.getInt("revision");
        covers.refresh(getContentResolver(),folders,lan);
        if(paused||config.optBoolean("paused")){
            if(!prefs.getBoolean("wasPaused",false))event("Tạm dừng sao lưu","pause",0,0,0);
            prefs.edit().putBoolean("wasPaused",true).apply();
            String rem=UsbProgress.remainingSummary(config);
            String pauseMsg=rem.isEmpty()?"Đã tạm dừng":"Đã tạm dừng · "+rem;
            notifyState("LocalVault Sync · Đã tạm dừng",pauseMsg,0,0,false,false);
            configure(new JSONObject().put("status","Đã tạm dừng").put("error",false));
            lastScan=SystemClock.elapsedRealtime();
            return;
        }
        prefs.edit().putBoolean("wasPaused",false).apply();
        if(needsCharge){report("Chờ cắm sạc",false);lastScan=SystemClock.elapsedRealtime();return;}
        List<Item> selected=new ArrayList<>();
        JSONObject results=new JSONObject();
        JSONArray albums=config.getJSONArray("albums");
        boolean missing=false;
        for(int i=0;i<albums.length();i++){
            JSONObject a=albums.getJSONObject(i);
            if(a.getBoolean("selected")){
                List<Item> files=folders.get(a.getString("id"));
                results.put(a.getString("id"),files==null?"Không tìm thấy album":"Đã sao lưu toàn bộ");
                if(files!=null)selected.addAll(files);else missing=true;
            }
        }
        lastScan=SystemClock.elapsedRealtime();
        if(selected.isEmpty()){report(missing?"Không tìm thấy album đã chọn":"Chọn album để sao lưu",missing);return;}
        count=selected.size();done=errors=0;sent=total=0;lastReport=0;
        String firstIssue="";
        List<Item> pending=new ArrayList<>();
        for(int i=0;i<count;i+=300){
            if(interrupt())return;
            JSONArray batch=new JSONArray();
            int end=Math.min(i+300,count);
            for(int j=i;j<end;j++)batch.put(selected.get(j).meta);
            JSONArray states=lan.post("compare",new JSONObject().put("files",batch).put("verify",verify)).getJSONArray("states");
            for(int j=i;j<end;j++){
                Item item=selected.get(j);
                if(states.getString(j-i).equals("hash")){pending.add(item);total+=item.meta.getLong("size");}
                else if(states.getString(j-i).equals("unsupported")){
                    if(errors==0)firstIssue="Không hỗ trợ "+item.meta.optString("name");
                    errors++;results.put(item.meta.getString("album"),"Có tệp không hỗ trợ");
                }
                else if(states.getString(j-i).equals("deleted")){
                    done++;results.put(item.meta.getString("album"),"Đã bỏ qua tệp bị xóa trên PC");
                }
                else done++;
            }
        }
        uploaded=0;currentAlbum="";started=SystemClock.elapsedRealtime();
        speedWindowTime=started;speedWindowSent=0;
        hashMs=beginMs=chunkMs=chunks=0;
        hasPendingBackup=!pending.isEmpty();
        if(!pending.isEmpty()&&(visible||foreground)){
            if(visible)promote("Đang sao lưu");
        }
        if(!pending.isEmpty())reportTransfer();
        Future<Prefetched> nextPrefetch=null;
        try{
            for(int idx=0;idx<pending.size();idx++){
                if(interrupt())return;
                // Nhường băng thông Wi-Fi & đĩa PC khi người dùng đang xem video LAN trên điện thoại
                while(viewerStreamingActive && !interrupt()){
                    try{Thread.sleep(300);}catch(InterruptedException ie){Thread.currentThread().interrupt();return;}
                }
                Item item=pending.get(idx);
                Prefetched ready=null;
                if(nextPrefetch!=null){
                    try{
                        Prefetched pf=nextPrefetch.get();
                        if(pf!=null&&pf.item==item)ready=pf;
                    }catch(Exception ignored){}
                    nextPrefetch=null;
                }
                if(idx+1<pending.size()){
                    Item lookahead=pending.get(idx+1);
                    long nextSize=lookahead.meta.optLong("size");
                    if(nextSize>0 && nextSize<=4*1024*1024 && !prefetchExec.isShutdown()){
                        nextPrefetch=prefetchExec.submit(()->prefetchSmall(lookahead));
                    }
                }
                try{
                    currentAlbum=item.meta.optString("album");
                    if(!upload(item,ready))results.put(currentAlbum,"Đã bỏ qua tệp bị xóa trên PC");
                    done++;
                }catch(FileNotFoundException|EOFException e){
                    if(errors==0)firstIssue="Không đọc được "+item.meta.optString("name");
                    errors++;results.put(item.meta.getString("album"),"Còn tệp lỗi");
                }catch(IOException e){
                    if(e.getMessage()==null||!e.getMessage().startsWith("PC từ chối"))throw e;
                    if(errors==0)firstIssue=item.meta.optString("name")+" · "+e.getMessage();
                    errors++;results.put(item.meta.getString("album"),"Còn tệp lỗi");
                }
            }
        }finally{
            if(nextPrefetch!=null)nextPrefetch.cancel(true);
            hasPendingBackup=false;
        }
        if(!allowed(this)||missing){
            if(errors==0)firstIssue="Kiểm tra quyền truy cập ảnh và video trên điện thoại";
            errors++;
        }
        String result=errors>0?"Còn tệp lỗi · "+errors:
            uploaded==0?"Không có sự thay đổi":"Đã sao lưu hoàn thành · "+uploaded+" tệp";
        if(!hasEdits()){
            int completedScan=config.getInt("scan");
            if(interrupt())return;
            progress(result);
            configure(new JSONObject().put("results",results).put("revision",revision).put("status",result).put("error",errors>0));
            if(uploaded==0 && errors==0)revision=config.getInt("revision");
            else if(config.getInt("revision")!=revision)dirty=true;
            if(!pending.isEmpty()||errors>0){
                perf("finished");
                event("Sao lưu lên "+prefs.getString("vault","PC")+(firstIssue.isEmpty()?"":" · "+firstIssue),errors>0?"error":"done",uploaded,sent,errors);
            }
            prefs.edit().putInt("scan",completedScan).putBoolean("verify",false).apply();
        }
    }
    boolean interrupt(){
        if(worker.isShutdown()||hasEdits()||prefs.contains("invite")||(!visible&&!foreground)
            ||config.optBoolean("paused")||revision!=config.optInt("revision")){
            dirty=true;return true;
        }
        return false;
    }

    JSONArray catalog()throws Exception{return catalog(folders);}
    JSONArray catalog(LinkedHashMap<String,List<Item>> folders)throws Exception{
        folders.clear();
        ContentResolver resolver=getContentResolver();
        String[] columns={_ID,DISPLAY_NAME,SIZE,DATE_MODIFIED,RELATIVE_PATH,VOLUME_NAME,MediaStore.Files.FileColumns.MEDIA_TYPE};
        try(Cursor c=resolver.query(MediaStore.Files.getContentUri("external"),columns,
            "media_type IN (1,3) AND is_pending=0 AND _size>0",null,DATE_MODIFIED+" DESC, "+_ID+" DESC")){
            if(c==null)throw new IOException();
            while(c.moveToNext()){
                String volume=c.getString(5);
                String folder=volume+"/"+c.getString(4);
                long id=c.getLong(0);
                Uri base=c.getInt(6)==1?MediaStore.Images.Media.getContentUri(volume):MediaStore.Video.Media.getContentUri(volume);
                Uri uri=MediaStore.setRequireOriginal(ContentUris.withAppendedId(base,id));
                JSONObject f=new JSONObject().put("id",volume+"/"+id).put("album",folder).put("name",c.getString(1))
                    .put("size",c.getLong(2)).put("modified",c.getLong(3));
                folders.computeIfAbsent(folder,k->new ArrayList<>()).add(new Item(uri,f));
            }
        }
        JSONArray result=new JSONArray();
        for(Map.Entry<String,List<Item>> entry:folders.entrySet()){
            long bytes=0;
            for(Item item:entry.getValue())bytes+=item.meta.getLong("size");
            String path=entry.getKey();
            result.put(new JSONObject().put("id",path).put("name",path.substring(path.indexOf('/')+1))
                .put("count",entry.getValue().size()).put("bytes",bytes));
        }
        return result;
    }

    InputStream open(Uri uri)throws Exception{
        InputStream in=getContentResolver().openInputStream(uri);
        if(in==null)throw new FileNotFoundException();
        return in;
    }
    void reportTransfer()throws Exception{
        perf("progress");
        long now=SystemClock.elapsedRealtime();
        lastReport=now;
        long winMs=Math.max(1,now-speedWindowTime);
        long winBytes=Math.max(0,sent-speedWindowSent);
        double speed=winBytes>0 && winMs>=300
            ? (winBytes*1000d/winMs)
            : (sent*1000d/Math.max(1,now-started));
        if(winMs>=3500){speedWindowTime=now;speedWindowSent=sent;}
        int left=Math.max(0,count-done);
        transfer=new Transfer(done,count,sent,left,(int)(100d*done/Math.max(1,count)),speed,currentAlbum,System.currentTimeMillis()-lastReport+started);
        String text=String.format(Locale.forLanguageTag("vi-VN"),"Đang sao lưu · Còn %,d tệp (%,d/%,d) · %.1f MB",left,done,count,sent/1048576d);
        if(speed>0)text+=String.format(Locale.getDefault()," · %.1f MB/s · ~%d s",speed/1048576,(long)(Math.max(0,total-sent)/speed));
        String notifText=String.format(Locale.forLanguageTag("vi-VN"),"Còn %,d tệp (%,d/%,d)",left,done,count);
        if(speed>0)notifText+=String.format(Locale.getDefault()," · %.1f MB/s",speed/1048576);
        notifyState("LocalVault Sync · Đang sao lưu",notifText,count,done,true,count==0);
        status=text;
        configure(new JSONObject().put("status",text).put("progress",new JSONObject()
            .put("done",done).put("count",count).put("sent",sent).put("total",total).put("speed",speed)));
    }
    private Prefetched prefetchSmall(Item item){
        try{
            long size=item.meta.getLong("size");
            if(size<=0||size>4*1024*1024)return null;
            byte[] data=new byte[(int)size];
            MessageDigest sha=MessageDigest.getInstance("SHA-256");
            try(InputStream in=open(item.uri)){
                int n=UploadBlock.read(in,data,size);
                if(in.read()!=-1)return null;
                sha.update(data,0,n);
                String hash=Lan.hex(sha.digest());
                String sourceId=item.meta.optString("id");
                long modified=item.meta.optLong("modified");
                String cacheKey=sourceId+":"+size+":"+modified;
                DownloadWorker.cacheHash(cacheKey,hash);
                if(hashIndex!=null)hashIndex.put(sourceId,size,modified,hash);
                return new Prefetched(item,hash,data,n);
            }
        }catch(Exception ignored){return null;}
    }

    boolean upload(Item item,Prefetched prefetched)throws Exception{
        long size=item.meta.getLong("size");
        if(prefetched!=null && prefetched.len==size && lan.singleShot && size<=4*1024*1024){
            long mark=SystemClock.elapsedRealtime();
            JSONObject res=lan.uploadSingleShot(item.meta.put("hash",prefetched.hash),prefetched.data,prefetched.len);
            chunkMs+=SystemClock.elapsedRealtime()-mark;
            chunks++;
            String st=res.optString("state");
            if("saved".equals(st)){
                sent+=size;
                uploaded++;
                long now=SystemClock.elapsedRealtime();
                if(now-lastReport>=1200)reportTransfer();
                return true;
            }
            if("deleted".equals(st)){
                total-=size;
                return false;
            }
            throw new EOFException();
        }
        byte[] buf=uploadBuffer();
        long mark=SystemClock.elapsedRealtime();
        String sourceId=item.meta.optString("id");
        long modified=item.meta.optLong("modified");
        String cacheKey=sourceId+":"+size+":"+modified;
        String hash=prefetched!=null?prefetched.hash:DownloadWorker.HASH_CACHE.get(cacheKey);
        if(hash==null && hashIndex!=null)hash=hashIndex.get(sourceId,size,modified);
        boolean bufferedInMemory=false;
        byte[] smallBuf=buf;
        if(prefetched!=null && prefetched.len==size){
            smallBuf=prefetched.data;
            bufferedInMemory=true;
        }else if(hash==null){
            MessageDigest sha=MessageDigest.getInstance("SHA-256");
            // One buffer serves both passes. Keep small files intact until /begin replies.
            try(InputStream in=open(item.uri)){
                for(long read=0;read<size;){
                    if(interrupt())throw new InterruptedIOException();
                    int n=UploadBlock.read(in,buf,size-read);
                    sha.update(buf,0,n);read+=n;
                    if(SystemClock.elapsedRealtime()-lastReport>=3000)reportTransfer();
                }
                if(in.read()!=-1)throw new EOFException();
            }
            hash=Lan.hex(sha.digest());
            DownloadWorker.cacheHash(cacheKey,hash);
            if(hashIndex!=null)hashIndex.put(sourceId,size,modified,hash);
            bufferedInMemory=size<=buf.length;
        }
        hashMs+=SystemClock.elapsedRealtime()-mark;
        if(bufferedInMemory && lan.singleShot && size<=4*1024*1024){
            mark=SystemClock.elapsedRealtime();
            JSONObject res=lan.uploadSingleShot(item.meta.put("hash",hash),smallBuf,(int)size);
            chunkMs+=SystemClock.elapsedRealtime()-mark;
            chunks++;
            String st=res.optString("state");
            if("saved".equals(st)){
                sent+=size;
                uploaded++;
                long now=SystemClock.elapsedRealtime();
                if(now-lastReport>=1200)reportTransfer();
                return true;
            }
            if("deleted".equals(st)){
                total-=size;
                return false;
            }
            throw new EOFException();
        }
        mark=SystemClock.elapsedRealtime();
        JSONObject next=lan.post("begin",item.meta.put("hash",hash));
        beginMs+=SystemClock.elapsedRealtime()-mark;
        if(!"send".equals(next.getString("state"))){
            total-=size;
            return "saved".equals(next.optString("state"));
        }
        long offset=next.getLong("offset");
        if(offset<0||offset>=size)throw new IOException("PC từ chối vị trí tiếp tục");
        total-=offset;
        try(InputStream in=bufferedInMemory
                ?new ByteArrayInputStream(smallBuf,0,(int)size):open(item.uri)){
            long skip=offset;
            if(skip>0 && in instanceof FileInputStream fis){
                try{fis.getChannel().position(fis.getChannel().position()+skip);skip=0;}
                catch(IOException ignored){}
            }
            while(skip>0){
                long n=in.skip(skip);
                if(n==0){if(in.read()<0)throw new EOFException();n=1;}
                skip-=n;
            }
            while(offset<size){

                if(interrupt())throw new InterruptedIOException();
                while(viewerStreamingActive && !interrupt()){
                    try{Thread.sleep(250);}catch(InterruptedException ie){Thread.currentThread().interrupt();throw new InterruptedIOException();}
                }
                int n=UploadBlock.read(in,buf,size-offset);
                mark=SystemClock.elapsedRealtime();
                next=lan.request("chunk",buf,n,hash,offset);
                chunkMs+=SystemClock.elapsedRealtime()-mark;
                chunks++;
                sent+=n;offset+=n;
                long now=SystemClock.elapsedRealtime();
                if(now-lastReport>=1200)reportTransfer();
            }
        }
        if(!"saved".equals(next.optString("state")))throw new EOFException();
        uploaded++;
        return true;
    }
}
