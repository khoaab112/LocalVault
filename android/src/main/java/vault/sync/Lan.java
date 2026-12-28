package vault.sync;

import android.content.SharedPreferences;
import org.json.*;
import javax.net.ssl.*;
import java.io.*;
import java.net.*;
import java.nio.charset.StandardCharsets;
import java.security.*;
import java.security.cert.*;
import java.util.*;

final class Lan {
    private final SharedPreferences prefs;
    private final String pin;
    private final SSLSocketFactory factory;
    private final HostnameVerifier verifier;
    private String address;
    volatile String previewSession="";
    boolean folderBatch;
    boolean singleShot;
    int chunkLimit=4*1024*1024;
    private static final int PORT=48672;

    static String hex(byte[] bytes){
        StringBuilder s=new StringBuilder();
        for(byte b:bytes)s.append(Character.forDigit((b>>4)&15,16)).append(Character.forDigit(b&15,16));
        return s.toString();
    }

    Lan(SharedPreferences p,String fingerprint) throws Exception {
        prefs=p;
        pin=fingerprint;
        if(!pin.matches("[A-F0-9]{64}"))throw new IOException("QR không hợp lệ");
        SSLContext tls=SSLContext.getInstance("TLS");
        tls.init(null,new TrustManager[]{new X509TrustManager(){
            public X509Certificate[] getAcceptedIssuers(){return new X509Certificate[0];}
            public void checkClientTrusted(X509Certificate[] c,String s)throws CertificateException{throw new CertificateException();}
            public void checkServerTrusted(X509Certificate[] c,String s)throws CertificateException{
                try{
                    c[0].checkValidity();
                    if(!pin.equalsIgnoreCase(hex(MessageDigest.getInstance("SHA-256").digest(c[0].getEncoded()))))
                        throw new CertificateException("Sai kho");
                }catch(GeneralSecurityException e){throw new CertificateException(e);}
            }
        }},null);
        factory=tls.getSocketFactory();
        verifier=(host,session)->{
            try{return pin.equalsIgnoreCase(hex(MessageDigest.getInstance("SHA-256").digest(session.getPeerCertificates()[0].getEncoded())));}
            catch(Exception e){return false;}
        };
    }

    private boolean tryConnect(String ip,int connectTimeoutMs) {
        if(ip==null||!ip.matches("[0-9.]{7,15}"))return false;
        try{
            InetAddress a=InetAddress.getByName(ip);
            if(!a.isSiteLocalAddress()&&!a.isLinkLocalAddress())return false;
            try(SSLSocket test=(SSLSocket)factory.createSocket()){
                test.connect(new InetSocketAddress(a,PORT),connectTimeoutMs);
                test.setSoTimeout(2500);
                test.startHandshake();
                address=ip;
                prefs.edit().putString("ip",ip).apply();
                return true;
            }
        }catch(IOException ignored){return false;}
    }

    void find(JSONArray hints) throws Exception {
        String cached=hints==null?prefs.getString("ip",""):"";
        if(tryConnect(cached,500))return;
        LinkedHashSet<String> ips=new LinkedHashSet<>();
        if(hints!=null)for(int i=0;i<hints.length();i++)ips.add(hints.getString(i));
        try(DatagramSocket socket=new DatagramSocket()){
            socket.setBroadcast(true);
            byte[] query=("LV2 "+pin).getBytes(StandardCharsets.US_ASCII);
            Set<InetAddress> targets=new LinkedHashSet<>();
            targets.add(InetAddress.getByName("255.255.255.255"));
            try{
                Enumeration<NetworkInterface> ifaces=NetworkInterface.getNetworkInterfaces();
                while(ifaces!=null&&ifaces.hasMoreElements()){
                    NetworkInterface ni=ifaces.nextElement();
                    if(!ni.isUp()||ni.isLoopback())continue;
                    for(InterfaceAddress ia:ni.getInterfaceAddresses()){
                        InetAddress bcast=ia.getBroadcast();
                        if(bcast!=null)targets.add(bcast);
                    }
                }
            }catch(Exception ignored){}
            for(InetAddress target:targets){
                try{socket.send(new DatagramPacket(query,query.length,target,PORT));}catch(IOException ignored){}
            }
            long deadline=android.os.SystemClock.elapsedRealtime()+550;
            DatagramPacket reply=new DatagramPacket(new byte[128],128);
            while(true){
                long left=deadline-android.os.SystemClock.elapsedRealtime();
                if(left<=0)break;
                socket.setSoTimeout((int)left);
                try{
                    socket.receive(reply);
                    if(Arrays.equals(query,Arrays.copyOf(reply.getData(),reply.getLength()))){
                        ips.add(reply.getAddress().getHostAddress());
                        break;
                    }
                }catch(SocketTimeoutException e){break;}
            }
        }catch(IOException ignored){}
        for(String ip:ips){
            if(ip.equals(cached))continue;
            if(tryConnect(ip,1000))return;
        }
        throw new IOException("Đang tìm PC");
    }

    JSONObject post(String path,JSONObject data)throws Exception {
        byte[] bytes=data.toString().getBytes(StandardCharsets.UTF_8);
        return request(path,bytes,bytes.length,null,0,null);
    }

    JSONObject request(String path,byte[] bytes,int n,String hash,long offset)throws Exception {
        return request(path,bytes,n,hash,offset,null);
    }

    JSONObject uploadSingleShot(JSONObject meta,byte[] bytes,int n)throws Exception {
        String metaB64=android.util.Base64.encodeToString(meta.toString().getBytes(StandardCharsets.UTF_8),android.util.Base64.NO_WRAP);
        return request("upload",bytes,n,null,0,metaB64);
    }

    JSONObject request(String path,byte[] bytes,int n,String hash,long offset,String metaB64)throws Exception {
        for(int attempt=0;attempt<2;attempt++){
            try{
                return requestOnce(path,bytes,n,hash,offset,metaB64,attempt>0);
            }catch(EOFException | SocketException e){
                if(attempt==1)throw e;
            }
        }
        throw new IOException("Kết nối LAN bị gián đoạn");
    }

    private JSONObject requestOnce(String path,byte[] bytes,int n,String hash,long offset,String metaB64,boolean forceFresh)throws Exception {
        HttpsURLConnection c=(HttpsURLConnection)new URL("https://"+address+":"+PORT+"/"+path).openConnection(Proxy.NO_PROXY);
        c.setSSLSocketFactory(factory);
        c.setHostnameVerifier(verifier);
        c.setConnectTimeout(4000);
        c.setReadTimeout(185000);
        c.setInstanceFollowRedirects(false);
        c.setRequestMethod("POST");
        c.setDoOutput(true);
        if(forceFresh)c.setRequestProperty("Connection","close");
        if(!path.equals("pair"))c.setRequestProperty("Authorization","Bearer "+prefs.getString("token",""));
        c.setRequestProperty("Content-Type",(hash==null&&metaB64==null)?"application/json":"application/octet-stream");
        if(hash!=null){
            c.setRequestProperty("X-Hash",hash);
            c.setRequestProperty("X-Offset",Long.toString(offset));
        }
        if(metaB64!=null){
            c.setRequestProperty("X-Meta",metaB64);
        }
        c.setFixedLengthStreamingMode(n);
        boolean ok=false;
        try{
            try(OutputStream out=c.getOutputStream()){out.write(bytes,0,n);}
            int code=c.getResponseCode();
            if(path.equals("config")){
                folderBatch="1".equals(c.getHeaderField("X-Folder-Batch"));
                singleShot="1".equals(c.getHeaderField("X-Single-Shot"));
                String cl=c.getHeaderField("X-Chunk-Limit");
                if(cl!=null){
                    try{chunkLimit=Math.max(4*1024*1024,Math.min(8*1024*1024,Integer.parseInt(cl.trim())));}
                    catch(NumberFormatException ignored){}
                }
                String session=c.getHeaderField("X-Preview-Session");
                previewSession=session==null?"":session;
            }
            if(code==401)throw new SecurityException("Kiểm tra quyền ghép nối hoặc album trên PC");
            if(code==507)throw new IOException("Kiểm tra ổ đĩa và dung lượng trên PC");
            if(code!=200)throw new IOException("PC từ chối tệp ("+code+")");
            try(BufferedReader r=new BufferedReader(new InputStreamReader(c.getInputStream(),StandardCharsets.UTF_8))){
                StringBuilder s=new StringBuilder();
                for(String line;(line=r.readLine())!=null;)s.append(line);
                JSONObject result=new JSONObject(s.toString());
                if(!path.equals("pair")&&!path.equals("previews"))SyncService.contact=android.os.SystemClock.elapsedRealtime();
                ok=true;
                return result;
            }
        }finally{if(!ok)c.disconnect();}
    }

    HttpsURLConnection openStream(String path, JSONObject data) throws Exception {
        byte[] bytes = data.toString().getBytes(StandardCharsets.UTF_8);
        HttpsURLConnection c = (HttpsURLConnection) new URL("https://" + address + ":" + PORT + "/" + path).openConnection(Proxy.NO_PROXY);
        c.setSSLSocketFactory(factory);
        c.setHostnameVerifier(verifier);
        c.setConnectTimeout(4000);
        c.setReadTimeout(185000);
        c.setInstanceFollowRedirects(false);
        c.setRequestMethod("POST");
        c.setDoOutput(true);
        c.setRequestProperty("Authorization", "Bearer " + prefs.getString("token", ""));
        c.setRequestProperty("Content-Type", "application/json");
        c.setFixedLengthStreamingMode(bytes.length);
        boolean ok = false;
        try {
            try (OutputStream out = c.getOutputStream()) { out.write(bytes); }
            int code = c.getResponseCode();
            if (code == 401) throw new SecurityException("Kiểm tra quyền ghép nối hoặc tệp bị chặn trên PC");
            if (code == 404) throw new FileNotFoundException("Tệp không còn tồn tại trên PC");
            if (code == 409) throw new IllegalStateException("Tác vụ đã tạm dừng hoặc hủy trên PC");
            if (code != 200) throw new IOException("PC từ chối tải tệp (" + code + ")");
            SyncService.contact = android.os.SystemClock.elapsedRealtime();
            ok = true;
            return c;
        } finally {
            if (!ok) c.disconnect();
        }
    }
}
