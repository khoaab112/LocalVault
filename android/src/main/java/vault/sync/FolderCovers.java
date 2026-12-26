package vault.sync;

import android.content.ContentResolver;
import android.graphics.*;
import android.net.Uri;
import android.util.Base64;
import android.util.Size;
import org.json.JSONObject;
import java.io.ByteArrayOutputStream;
import java.util.*;
import java.util.concurrent.*;

/** Small contact sheets only. Originals never pass through the preview endpoint. */
final class FolderCovers {
    private record Sample(Uri uri,long modified,long size){}
    private record Cover(List<Sample> sources,byte[] jpeg){}
    private static final Map<String,Cover> cache=new ConcurrentHashMap<>();
    private static final android.util.LruCache<String,Bitmap> decoded=new android.util.LruCache<>(80);
    private static final java.util.concurrent.atomic.AtomicInteger version=new java.util.concurrent.atomic.AtomicInteger();
    private final ExecutorService worker=Executors.newSingleThreadExecutor();
    private volatile int generation;
    private volatile String sent="";
    private Future<?> pending;

    static int version(){return version.get();}
    static Bitmap image(String id){
        Cover c=cache.get(id);
        if(c==null)return null;
        Bitmap image=decoded.get(id);
        if(image==null){
            image=BitmapFactory.decodeByteArray(c.jpeg,0,c.jpeg.length);
            if(image!=null)decoded.put(id,image);
        }
        return image;
    }
    void cancel(){
        generation++;
        if(pending!=null)pending.cancel(true);
        sent="";
    }
    void close(){cancel();worker.shutdownNow();}

    void refresh(ContentResolver resolver,Map<String,List<SyncService.Item>> folders,Lan lan){
        generation++;
        if(pending!=null)pending.cancel(true);
        int current=generation;
        Map<String,List<Sample>> input=new LinkedHashMap<>();
        for(var entry:folders.entrySet()){
            var items=entry.getValue();
            var samples=new ArrayList<Sample>();
            for(int i=0;i<(items.size()>=4?4:1);i++){
                var item=items.get(i);
                samples.add(new Sample(item.uri().buildUpon().clearQuery().build(),
                    item.meta().optLong("modified"),item.meta().optLong("size")));
            }
            input.put(entry.getKey(),samples);
        }
        pending=worker.submit(()->{
            boolean changed=cache.keySet().retainAll(input.keySet());
            int completed=0;
            for(var e:input.entrySet()){
                if(current!=generation)return;
                Cover old=cache.get(e.getKey());
                if(old!=null&&old.sources.equals(e.getValue()))continue;
                byte[] jpeg=draw(resolver,e.getValue());
                if(current!=generation)return;
                decoded.remove(e.getKey());
                if(jpeg!=null)cache.put(e.getKey(),new Cover(e.getValue(),jpeg));
                else cache.remove(e.getKey());
                changed=true;
                if(++completed%16==0)version.incrementAndGet();
            }
            if(changed){sent="";version.incrementAndGet();}
            if(lan!=null)send(lan,current);
        });
    }
    void shareIfRequested(Lan lan){
        if(lan.previewSession.isEmpty()||lan.previewSession.equals(sent)||pending!=null&&!pending.isDone())return;
        int current=generation;
        pending=worker.submit(()->send(lan,current));
    }
    private void send(Lan lan,int current){
        String session=lan.previewSession;
        if(session.isEmpty()||session.equals(sent))return;
        try{
            JSONObject batch=new JSONObject();
            for(var entry:cache.entrySet()){
                if(current!=generation||!session.equals(lan.previewSession))return;
                batch.put(entry.getKey(),Base64.encodeToString(entry.getValue().jpeg,Base64.NO_WRAP));
                if(batch.length()==16){
                    lan.post("previews",new JSONObject().put("session",session).put("images",batch));
                    batch=new JSONObject();
                }
            }
            if(current!=generation)return;
            if(batch.length()>0)lan.post("previews",new JSONObject().put("session",session).put("images",batch));
            sent=session;
        }catch(Exception ignored){ /* Preview failures must not interrupt backup. */ }
    }
    private static byte[] draw(ContentResolver resolver,List<Sample> samples){
        Bitmap sheet=Bitmap.createBitmap(160,160,Bitmap.Config.ARGB_8888);
        try{
            Canvas canvas=new Canvas(sheet);
            canvas.drawColor(Color.rgb(233,239,247));
            Paint paint=new Paint(Paint.ANTI_ALIAS_FLAG|Paint.FILTER_BITMAP_FLAG);
            boolean any=false;
            int n=samples.size()==4?78:160;
            for(int i=0;i<samples.size();i++){
                Bitmap b=null,copy=null;
                try{
                    b=resolver.loadThumbnail(samples.get(i).uri,new Size(n,n),null);
                    Bitmap src=b;
                    if(b.getConfig()==Bitmap.Config.HARDWARE){
                        copy=b.copy(Bitmap.Config.ARGB_8888,false);
                        src=copy;
                    }
                    int side=Math.min(src.getWidth(),src.getHeight());
                    int x=(src.getWidth()-side)/2,y=(src.getHeight()-side)/2;
                    int left=(i%2)*82,top=(i/2)*82;
                    canvas.drawBitmap(src,new Rect(x,y,x+side,y+side),new Rect(left,top,left+n,top+n),paint);
                    any=true;
                }catch(Exception ignored){}
                finally{
                    if(copy!=null)copy.recycle();
                    if(b!=null)b.recycle();
                }
            }
            if(!any)return null;
            ByteArrayOutputStream bytes=new ByteArrayOutputStream();
            sheet.compress(Bitmap.CompressFormat.JPEG,76,bytes);
            return bytes.toByteArray();
        }finally{
            sheet.recycle();
        }
    }
}
