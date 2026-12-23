package vault.sync;

import android.app.*;
import android.content.*;
import android.content.pm.PackageManager;
import android.graphics.*;
import android.graphics.drawable.GradientDrawable;
import android.text.TextUtils;
import android.os.*;
import android.view.*;
import android.widget.*;

import org.json.*;
import java.util.*;
import static android.Manifest.permission.*;

public class MainActivity extends Activity {
    SharedPreferences prefs;
    DeviceIdentity identity;
    TextView device;
    TextView vault,status;
    Button pause,grant,scanButton,save,all;
    TextView pairing,summary;
    final Map<String,Boolean> draft=new LinkedHashMap<>();
    String profile="";
    LinearLayout albums;
    String rendered;
    final Handler handler=new Handler(Looper.getMainLooper());
    final Runnable update=new Runnable(){public void run(){render();handler.postDelayed(this,750);}};
    int dp(int n){return Math.round(n*getResources().getDisplayMetrics().density);}
    LinearLayout column(){
        LinearLayout l=new LinearLayout(this);
        l.setOrientation(LinearLayout.VERTICAL);
        return l;
    }
    TextView label(LinearLayout l,String s,int size){
        TextView t=new TextView(this);
        t.setText(s);t.setTextSize(size);t.setTextColor(Color.rgb(25,51,84));
        t.setPadding(0,dp(8),0,dp(8));
        l.addView(t);return t;
    }
    Button button(LinearLayout l,String text,Runnable run){
        Button b=new Button(this);
        b.setTextSize(14);b.setTextColor(0xff075ca9);
        b.setBackground(round(0xffe5f0ff,0xffc9def8,1,10));
        b.setPadding(dp(12),0,dp(12),0);b.setMinHeight(dp(42));b.setMinimumHeight(dp(42));
        b.setElevation(0);b.setStateListAnimator(null);
        b.setText(text);b.setAllCaps(false);b.setOnClickListener(v->run.run());
        LinearLayout.LayoutParams lp=new LinearLayout.LayoutParams(
            l.getOrientation()==LinearLayout.HORIZONTAL?0:-1,-2,l.getOrientation()==LinearLayout.HORIZONTAL?1:0);
        lp.setMargins(dp(3),dp(4),dp(3),dp(4));
        l.addView(b,lp);return b;
    }
    void scan(){
        if(checkSelfPermission(CAMERA)!=PackageManager.PERMISSION_GRANTED)requestPermissions(new String[]{CAMERA},2);
        else startActivityForResult(new Intent(this,ScannerActivity.class),42);
    }
    void permissions(){
        List<String> names=new ArrayList<>();
        if(Build.VERSION.SDK_INT>=33)Collections.addAll(names,READ_MEDIA_IMAGES,READ_MEDIA_VIDEO,POST_NOTIFICATIONS);
        else names.add(READ_EXTERNAL_STORAGE);
        names.add(ACCESS_MEDIA_LOCATION);
        requestPermissions(names.toArray(new String[0]),1);
    }
    @Override public void onRequestPermissionsResult(int request,String[] names,int[] results){
        super.onRequestPermissionsResult(request,names,results);
        if(request==2&&checkSelfPermission(CAMERA)==0)scan();
        if(request==1)start();
    }
    void start(){
        if(prefs.contains("token")||prefs.contains("invite"))startService(new Intent(this,SyncService.class));
    }
    @Override protected void onActivityResult(int request,int result,Intent data){
        super.onActivityResult(request,result,data);
        String qr=request==42&&result==RESULT_OK&&data!=null?data.getStringExtra("qr"):null;
        if(qr!=null){
            SyncService.pairingMessage="Đã quét QR · Đang kết nối với PC";
            SyncService.pairingUntil=SystemClock.elapsedRealtime()+15000;
            prefs.edit().putString("invite",qr).apply();
            start();
        }
    }
    void change(String album,boolean value){
        try{
            JSONObject c=new JSONObject(prefs.getString("config","{}"));
            JSONObject edit=new JSONObject().put("revision",c.optInt("revision"));
            if(album==null)edit.put("paused",value);
            else edit.put("album",album).put("selected",value);
            prefs.edit().putString("edit:"+(album==null?"pause":album),edit.toString()).apply();
            start();
        }catch(JSONException ignored){}
    }

    public void onCreate(Bundle state){
        super.onCreate(state);
        getWindow().getDecorView().setSystemUiVisibility(View.SYSTEM_UI_FLAG_LIGHT_STATUS_BAR|View.SYSTEM_UI_FLAG_LIGHT_NAVIGATION_BAR);
        prefs=getSharedPreferences("vault",MODE_PRIVATE);
        identity=new DeviceIdentity(this);
        build();
    }
    void rename(){
            EditText input=new EditText(this);
            input.setSingleLine(true);
            input.setFilters(new android.text.InputFilter[]{new android.text.InputFilter.LengthFilter(48)});
            input.setText(prefs.getString("deviceAlias",""));
            input.setHint(identity.systemName());
            new AlertDialog.Builder(this).setTitle("Tên hiển thị trong LocalVault")
                .setMessage("Để trống để dùng tên trong cài đặt Android. Mã thiết bị sẽ giữ nguyên.")
                .setView(input).setNegativeButton("Hủy",null)
                .setPositiveButton("Lưu",(dialog,which)->{
                    prefs.edit().putString("deviceAlias",input.getText().toString().trim()).apply();
                    showDevice();
                    start();
                }).show();
    }
    final int blue=0xff106ec8,ink=0xff172535,muted=0xff637389;
    LinearLayout[] pages=new LinearLayout[3];
    Button[] nav=new Button[3],filters=new Button[4];
    LinearLayout footer,events,preview;
    TextView choice,folderInfo,speed,stats,live;
    ImageView thumb;
    Stripes meter,liveMeter;
    LinearLayout backup;
    boolean halted;
    Ring ring;
    TextView connectionNote;
    Button date;
    int tab,filter;
    String day="",lastEvents="";
    ScrollView[] scrolls=new ScrollView[3];

    LinearLayout row(LinearLayout parent){
        LinearLayout l=new LinearLayout(this);l.setGravity(Gravity.CENTER_VERTICAL);parent.addView(l);return l;
    }
    LinearLayout card(LinearLayout parent){
        LinearLayout l=column();
        l.setBackground(round(Color.WHITE,0xffdfe5ec,1,13));
        l.setPadding(dp(14),dp(12),dp(14),dp(12));l.setElevation(dp(1));
        LinearLayout.LayoutParams lp=new LinearLayout.LayoutParams(-1,-2);
        lp.setMargins(dp(2),dp(8),dp(2),dp(8));parent.addView(l,lp);return l;
    }
    void expand(View v){v.setLayoutParams(new LinearLayout.LayoutParams(0,-2,1));}
    TextView title(LinearLayout l,String s,int size){
        TextView t=label(l,s,size);t.setTypeface(Typeface.DEFAULT_BOLD);t.setTextColor(ink);return t;
    }
    void divider(LinearLayout l){
        View v=new View(this);v.setBackgroundColor(0xffe6ebf2);l.addView(v,-1,dp(1));
    }
    Button small(LinearLayout l,String s,Runnable action){
        Button b=button(l,s,action);b.setLayoutParams(new LinearLayout.LayoutParams(-2,dp(40)));
        b.setBackground(round(Color.WHITE,0xffdfe5ec,1,10));return b;
    }
    void go(int index){
        if(tab==1&&index!=1)draft.clear();
        tab=index;
        for(int i=0;i<3;i++){
            scrolls[i].setVisibility(i==index?View.VISIBLE:View.GONE);
            nav[i].setCompoundDrawableTintList(android.content.res.ColorStateList.valueOf(i==index?blue:muted));nav[i].setTextColor(i==index?blue:muted);
            nav[i].setBackgroundColor(Color.WHITE);
            var symbol=getDrawable(new int[]{R.drawable.lv_cloud,R.drawable.lv_folder,R.drawable.lv_past}[i]).mutate();
            symbol.setTint(i==index?blue:muted);
            android.graphics.drawable.LayerDrawable pill=new android.graphics.drawable.LayerDrawable(
                new android.graphics.drawable.Drawable[]{round(i==index?0xffe8f4ff:Color.WHITE,0,0,18),symbol});
            pill.setLayerInset(1,dp(18),dp(3),dp(18),dp(3));
            pill.setBounds(0,0,dp(60),dp(29));
            nav[i].setCompoundDrawableTintList(null);
            nav[i].setCompoundDrawables(null,pill,null,null);
            nav[i].setSelected(i==index);
        }
        footer.setVisibility(index==1?View.VISIBLE:View.GONE);
        rendered=null;render();
    }
    @Override public void onBackPressed(){if(tab!=0)go(0);else super.onBackPressed();}
    String size(long n){return android.text.format.Formatter.formatShortFileSize(this,n);}
    String fmt(long time,String pattern){return new java.text.SimpleDateFormat(pattern,Locale.getDefault()).format(new Date(time));}
    void pickDate(){
        Calendar c=Calendar.getInstance();
        DatePickerDialog dialog=new DatePickerDialog(this,(picker,y,m,d)->{
            c.set(y,m,d);day=fmt(c.getTimeInMillis(),"dd/MM/yyyy");lastEvents="";render();
        },c.get(Calendar.YEAR),c.get(Calendar.MONTH),c.get(Calendar.DAY_OF_MONTH));
        dialog.setButton(-3,"Tất cả ngày",(dlg,i)->{day="";lastEvents="";render();});dialog.show();
    }
    TextView totalSize,pcInfo;
    ProgressBar selection;
    final List<String> displayed=new ArrayList<>();
    void deleteLog(List<String> ids){
        if(ids.isEmpty()){Toast.makeText(this,"Không có sự kiện để xóa",Toast.LENGTH_SHORT).show();return;}
        Set<String> targets=new HashSet<>(ids);
        new AlertDialog.Builder(this).setTitle("Xóa "+ids.size()+" sự kiện đang hiển thị?")
            .setMessage("Chỉ xóa lịch sử trên điện thoại. Ảnh và tiến độ sao lưu vẫn được giữ.")
            .setNegativeButton("Hủy",null).setPositiveButton("Xóa",(dialog,index)->{
                synchronized(SyncService.eventLock){
                    try{
                        JSONArray current=new JSONArray(prefs.getString("events","[]"));
                        for(int i=current.length()-1;i>=0;i--)
                            if(targets.remove(current.getJSONObject(i).optString("uid")))current.remove(i);
                        prefs.edit().putString("events",current.toString()).apply();
                    }catch(JSONException ignored){}
                }
                lastEvents="";logPage();
            }).show();
    }
    String eventData(){
        synchronized(SyncService.eventLock){
            String raw=prefs.getString("events","[]");
            if(raw.equals("[]")||raw.contains("\"uid\"")&&raw.equals(cachedLog))return raw;
            try{
                JSONArray log=new JSONArray(raw);
                for(int i=0;i<log.length();i++){
                    JSONObject e=log.getJSONObject(i);
                    if(!e.has("uid"))e.put("uid",UUID.randomUUID().toString());
                }
                cachedLog=log.toString();
                if(!raw.equals(cachedLog))prefs.edit().putString("events",cachedLog).apply();
                return cachedLog;
            }catch(JSONException ex){return raw;}
        }
    }
    String cachedLog="";
    void logPage(){
        String raw=eventData();
        if((raw+filter+day+liveCard.getVisibility()).equals(lastEvents))return;
        lastEvents=raw+filter+day+liveCard.getVisibility();events.removeAllViews();displayed.clear();LinearLayout groupCard=null;
        date.setText(day.isEmpty()?"Lọc ngày":day);
        for(int i=0;i<filters.length;i++){
            filters[i].setBackground(round(i==filter?blue:Color.WHITE,0xffdce4ee,1,22));
            filters[i].setTextColor(i==filter?Color.WHITE:ink);
        }
        int files=0,errors=0;long bytes=0;String previous="";
        try{
            JSONArray a=new JSONArray(raw);
            for(int i=a.length()-1;i>=0;i--){
                JSONObject e=a.getJSONObject(i);
                long when=e.getLong("time");String group=fmt(when,"dd/MM/yyyy"),kind=e.optString("type");
                if(!day.isEmpty()&&!day.equals(group))continue;
                int failures=Math.max(kind.equals("error")?1:0,e.optInt("errors"));
                boolean failed=failures>0;
                if(filter==1&&(failed||!kind.equals("done"))
                        ||filter==2&&(failed||!kind.equals("pause"))
                        ||filter==3&&!failed)continue;
                if(!group.equals(previous)){
                    label(events,(group.equals(fmt(System.currentTimeMillis(),"dd/MM/yyyy"))?"HÔM NAY  ·  ":"")+group,13).setTextColor(muted);
                    groupCard=card(events);groupCard.setPadding(dp(12),dp(2),dp(4),dp(2));previous=group;
                }
                files+=e.optInt("files");bytes+=e.optLong("bytes");errors+=failures;
                if(groupCard.getChildCount()>0)divider(groupCard);
                LinearLayout box=row(groupCard);box.setMinimumHeight(dp(47));
                boolean ok=kind.equals("done")||kind.equals("info");
                TextView sign=title(box,failed?"!":ok?"✓":"Ⅱ",17);sign.setGravity(Gravity.CENTER);sign.setPadding(0,0,0,0);
                sign.setLayoutParams(new LinearLayout.LayoutParams(dp(26),dp(26)));sign.setBackground(round(failed?0xffffe6e5:ok?0xffdff6ec:0xfffff1d2,0,0,16));sign.setTextColor(failed?0xffb52c28:ok?0xff0b9664:0xffbb7600);
                TextView desc=label(box,"",14);desc.setPadding(dp(12),0,0,0);expand(desc);
                if(failed)desc.setTextColor(0xffb52c28);
                desc.setText((failed?failures+" lỗi · ":"")+e.optString("title")+"\n"+fmt(when,"HH:mm")+(e.optLong("bytes")>0?"  ·  "+e.optInt("files")+" mục mới  ·  "+size(e.optLong("bytes")):""));
                desc.setPadding(dp(10),dp(5),0,dp(5));
                String uid=e.getString("uid");displayed.add(uid);
                ImageButton remove=new ImageButton(this);remove.setImageResource(R.drawable.lv_delete);
                remove.setBackgroundColor(Color.TRANSPARENT);remove.setContentDescription("Xóa sự kiện "+fmt(when,"HH:mm"));
                remove.setOnClickListener(v->deleteLog(Collections.singletonList(uid)));box.addView(remove,dp(44),dp(46));
            }
        }catch(JSONException ignored){}
        metrics[0].setText(String.format("%,d",files));metrics[1].setText(size(bytes));metrics[2].setText(""+errors);
        metrics[2].setTextColor(errors>0?0xffb52c28:0xff17ab7b);
        if(events.getChildCount()==0&&liveCard.getVisibility()!=View.VISIBLE)label(events,"Chưa có hoạt động phù hợp.",14);
    }
    void icon(TextView v,int resource){
        v.setCompoundDrawablesRelativeWithIntrinsicBounds(resource,0,0,0);v.setCompoundDrawablePadding(dp(10));
    }
    LinearLayout liveCard;

    TextView hint;
    TextView[] metrics=new TextView[3];
    void lines(TextView t,String first,String second){
        android.text.SpannableString value=new android.text.SpannableString(first+"\n"+second);
        value.setSpan(new android.text.style.StyleSpan(Typeface.BOLD),0,first.length(),33);
        value.setSpan(new android.text.style.ForegroundColorSpan(muted),first.length()+1,value.length(),33);
        value.setSpan(new android.text.style.RelativeSizeSpan(.85f),first.length()+1,value.length(),33);
        t.setTextColor(ink);t.setTextSize(16);t.setLineSpacing(dp(2),1);t.setText(value);
    }
    class Stripes extends View {
        final Paint paint=new Paint(Paint.ANTI_ALIAS_FLAG);
        int percent;
        Stripes(){super(MainActivity.this);}
        void setProgress(int n){percent=Math.max(0,Math.min(100,n));invalidate();}
        protected void onDraw(Canvas c){
            int w=getWidth(),h=getHeight();
            paint.setColor(0xffe3eaf1);c.drawRoundRect(0,0,w,h,h/2f,h/2f,paint);
            float end=w*percent/100f;
            c.save();Path mask=new Path();mask.addRoundRect(0,0,end,h,h/2f,h/2f,Path.Direction.CW);c.clipPath(mask);
            paint.setShader(new LinearGradient(0,0,Math.max(1,end),0,0xff13b98b,blue,Shader.TileMode.CLAMP));
            c.drawRect(0,0,end,h,paint);paint.setShader(null);
            float pitch=dp(16);paint.setStrokeWidth(dp(5));paint.setColor(0x59ffffff);
            for(float x=pitch*(SystemClock.uptimeMillis()%700)/700f-pitch;x<end+h;x+=pitch)c.drawLine(x,h,x+h,0,paint);
            c.restore();if(isShown())postInvalidateDelayed(32);
        }
    }
    class Ring extends View {
        Ring(){super(MainActivity.this);}
        protected void onDraw(Canvas c){
            Paint p=new Paint(Paint.ANTI_ALIAS_FLAG);
            p.setStyle(Paint.Style.STROKE);p.setStrokeWidth(dp(2));p.setStrokeCap(Paint.Cap.ROUND);
            float r=getWidth()/2f;
            p.setShader(new LinearGradient(0,0,2*r,2*r,0xff26c18e,blue,Shader.TileMode.CLAMP));
            if(halted){p.setShader(null);p.setColor(0xffa1aebf);}
            c.save();if(!halted)c.rotate((SystemClock.uptimeMillis()%1600)*.225f,r,r);
            for(int i=0;i<16;i++)c.drawArc(3,3,2*r-3,2*r-3,i*22.5f,i>=12?22.5f:8,false,p);
            c.restore();if(!halted&&isShown())postInvalidateDelayed(24);
            c.drawLine(r,r*.62f,r,r*1.4f,p);c.drawLine(r,r*.62f,r*.65f,r,p);c.drawLine(r,r*.62f,r*1.35f,r,p);
        }
    }
    void build(){
        LinearLayout shell=column();shell.setBackgroundColor(0xfff4f6fa);
        shell.setOnApplyWindowInsetsListener((v,in)->{
            v.setPadding(in.getSystemWindowInsetLeft(),in.getSystemWindowInsetTop(),in.getSystemWindowInsetRight(),in.getSystemWindowInsetBottom());return in;
        });
        for(int i=0;i<3;i++){
            pages[i]=column();pages[i].setPadding(dp(12),dp(9),dp(12),dp(12));
            scrolls[i]=new ScrollView(this);scrolls[i].addView(pages[i]);shell.addView(scrolls[i],new LinearLayout.LayoutParams(-1,0,1));
        }
        LinearLayout root=pages[0],top=row(root);
        ImageView logo=new ImageView(this);logo.setImageResource(R.drawable.localvault);top.addView(logo,dp(25),dp(25));
        TextView brand=title(top," LocalVault Sync",21);expand(brand);
        scanButton=small(top,"Quét QR",this::scan);icon(scanButton,R.drawable.lv_qr);
        scanButton.setContentDescription("Quét QR ghép nối");
        pairing=label(root,"",15);pairing.setAccessibilityLiveRegion(View.ACCESSIBILITY_LIVE_REGION_POLITE);
        pairing.setPadding(dp(10),dp(10),dp(10),dp(10));
        grant=button(root,"Cấp quyền đọc ảnh và video",this::permissions);
        backup=card(root);LinearLayout line=row(backup);
        ring=new Ring();line.addView(ring,dp(41),dp(41));
        LinearLayout center=column();line.addView(center);expand(center);center.setPadding(dp(10),0,dp(7),0);
        LinearLayout heading=row(center);title(heading,"Sao lưu  ",17);
        speed=label(heading,"",12);speed.setTextColor(blue);speed.setBackground(round(0xffeaf4ff,0,0,14));speed.setPadding(dp(5),dp(3),dp(5),dp(3));
        status=label(center,"",13);status.setTextColor(muted);status.setPadding(0,0,0,dp(7));
        meter=new Stripes();
        center.addView(meter,-1,dp(8));line.setPadding(0,0,0,dp(15));divider(backup);
        thumb=new ImageView(this);thumb.setScaleType(ImageView.ScaleType.CENTER_CROP);
        thumb.setBackground(round(Color.WHITE,0,0,9));thumb.setClipToOutline(true);
        line.addView(thumb,dp(43),dp(55));
        LinearLayout bar=row(backup);bar.setPadding(0,dp(10),0,0);
        pause=button(bar,"Tạm dừng",()->change(null,!pause.getText().equals("Tiếp tục")));
        icon(pause,R.drawable.lv_pause);Button rescan=button(bar,"Quét lại",()->{prefs.edit().putBoolean("verify",true).apply();start();});icon(rescan,R.drawable.lv_sync);rescan.setBackground(round(Color.WHITE,0xffdfe5ec,1,10));
        LinearLayout hardware=card(root),deviceRow=row(hardware);
        device=label(deviceRow,"",15);expand(device);icon(device,R.drawable.lv_phone);
        Button rename=small(deviceRow,"Đổi tên",this::rename);icon(rename,R.drawable.lv_edit);
        rename.setBackground(round(0xffedf6ff,0,0,22));
        divider(hardware);vault=label(hardware,"",15);icon(vault,R.drawable.lv_pc);
        connectionNote=label(hardware,"",13);connectionNote.setTextColor(muted);

        hardware.setOnClickListener(v->new AlertDialog.Builder(this).setTitle("Đồng bộ điện thoại")
            .setMessage(SyncService.status).setPositiveButton("Quét lại",(a,b)->{prefs.edit().putBoolean("verify",true).apply();start();})
            .setNegativeButton("Đóng",null).show());
        LinearLayout folders=card(root),fl=row(folders);
        folderInfo=label(fl,"Thư mục sao lưu",14);expand(folderInfo);icon(folderInfo,R.drawable.lv_folder);
        preview=row(fl);title(fl,"  ›",21).setTextColor(muted);
        folders.setOnClickListener(v->go(1));
        LinearLayout settings=card(root);
        for(String key:new String[]{"charging","background"}){
            Switch toggle=new Switch(this);toggle.setText(key.equals("charging")?"Chỉ sao lưu khi sạc":"Tự động sao lưu chạy nền");
            icon(toggle,key.equals("charging")?R.drawable.lv_battery:R.drawable.lv_sync);toggle.setThumbTintList(android.content.res.ColorStateList.valueOf(Color.WHITE));
            toggle.setTrackDrawable(round(0xffe2e8f0,0,0,18));toggle.setSwitchMinWidth(dp(43));
            toggle.setTrackTintList(new android.content.res.ColorStateList(new int[][]{{android.R.attr.state_checked},{}},new int[]{blue,0xffdce4ed}));
            toggle.setTextSize(15);toggle.setTextColor(ink);toggle.setChecked(prefs.getBoolean(key,false));
            toggle.setOnCheckedChangeListener((v,b)->{prefs.edit().putBoolean(key,b).apply();start();});
            settings.addView(toggle,-1,dp(49));divider(settings);
        }
        TextView power=label(settings,"Cài đặt pin không hạn chế   ›\nGiữ kết nối khi khóa màn hình",14);lines(power,"Cài đặt pin không hạn chế   ›","Giữ kết nối khi khóa màn hình");icon(power,R.drawable.lv_shield);power.setOnClickListener(v->startActivity(new Intent(android.provider.Settings.ACTION_APPLICATION_DETAILS_SETTINGS,android.net.Uri.parse("package:"+getPackageName()))));
        TextView versionBadge=label(root,"ⓘ  Phiên bản v"+BuildConfig.VERSION_NAME,13);
        versionBadge.setTextColor(muted);
        versionBadge.setBackground(round(0xfff1f5f9,0xffdce4ee,1,20));
        versionBadge.setPadding(dp(12),dp(7),dp(12),dp(7));
        LinearLayout.LayoutParams badgeLayout=new LinearLayout.LayoutParams(-2,-2);
        badgeLayout.gravity=Gravity.START;
        badgeLayout.setMargins(0,dp(10),0,dp(16));
        versionBadge.setLayoutParams(badgeLayout);
        LinearLayout head=row(pages[1]);
        TextView back=title(head,"Thư mục sao lưu",19);icon(back,R.drawable.lv_arrow);expand(back);back.setOnClickListener(v->go(0));
        all=small(head,"Chọn tất cả",this::selectAll);all.setBackgroundColor(Color.TRANSPARENT);
        LinearLayout overview=card(pages[1]),totalsRow=row(overview);
        summary=label(totalsRow,"",13);summary.setTextColor(blue);summary.setTextSize(14);summary.setTypeface(Typeface.DEFAULT_BOLD);
        summary.setPadding(dp(9),dp(5),dp(9),dp(5));summary.setBackground(round(0xffdfedfc,0,0,12));
        summary.setLayoutParams(new LinearLayout.LayoutParams(-2,-2));
        totalSize=title(totalsRow,"",14);totalSize.setGravity(Gravity.END);expand(totalSize);
        selection=new ProgressBar(this,null,android.R.attr.progressBarStyleHorizontal);
        selection.setProgressTintList(android.content.res.ColorStateList.valueOf(0xff91c5ee));
        overview.addView(selection,-1,dp(16));
        hint=label(overview,"ⓘ  Nhấn giữ thư mục để xem đường dẫn",13);hint.setTextColor(muted);
        albums=column();pages[1].addView(albums);pcInfo=label(card(pages[1]),"",13);icon(pcInfo,R.drawable.lv_pc);
        footer=row(shell);footer.setBackground(round(Color.WHITE,0xffdde5ed,1,16));footer.setElevation(dp(4));footer.setPadding(dp(15),0,dp(14),0);
        choice=label(footer,"",13);expand(choice);
        save=small(footer,"Lưu và sao lưu",this::saveFolders);save.setTextColor(Color.WHITE);save.setBackground(round(blue,0,0,24));save.setPadding(dp(23),0,dp(23),0);
        head=row(pages[2]);expand(title(head,"Lịch sử",22));date=small(head,"Lọc ngày",this::pickDate);icon(date,R.drawable.lv_calendar);
        Button clear=small(head,"Xóa",()->deleteLog(displayed));icon(clear,R.drawable.lv_delete);
        clear.setBackground(round(0xffffe9e8,0xffefb1ad,1,10));clear.setTextColor(0xffb52c28);
        ((LinearLayout.LayoutParams)clear.getLayoutParams()).leftMargin=dp(6);
        LinearLayout filterBar=row(pages[2]);
        for(int i=0;i<filters.length;i++){
            int k=i;
            filters[i]=button(filterBar,new String[]{"Tất cả","Hoàn tất","Tạm dừng","Lỗi"}[i],()->{filter=k;render();});
            filters[i].setTextSize(12);filters[i].setPadding(0,0,0,0);
        }
        LinearLayout totals=row(card(pages[2]));
        for(int j=0;j<3;j++){
            if(j>0){View sep=new View(this);sep.setBackgroundColor(0xffe3e8ef);totals.addView(sep,dp(1),dp(34));}
            LinearLayout col=column();totals.addView(col);expand(col);
            if(j==2)col.setOnClickListener(v->{filter=filter==3?0:3;render();});
            metrics[j]=title(col,"",19);metrics[j].setGravity(Gravity.CENTER);metrics[j].setPadding(0,0,0,0);
            TextView sub=label(col,new String[]{"Đã sao lưu","Dung lượng","Lỗi"}[j],13);
            sub.setGravity(Gravity.CENTER);sub.setPadding(0,0,0,0);sub.setTextColor(muted);
        }
        liveCard=card(pages[2]);liveCard.setBackground(round(Color.WHITE,0xffacd3f5,1,13));
        live=label(liveCard,"",14);icon(live,R.drawable.lv_cloud);
        liveMeter=new Stripes();
        liveCard.addView(liveMeter,-1,dp(8));
        events=column();pages[2].addView(events);
        divider(shell);LinearLayout bottom=row(shell);bottom.setBackgroundColor(Color.WHITE);
        for(int i=0;i<3;i++){
            int k=i;nav[i]=button(bottom,new String[]{"Sao lưu","Thư mục","Lịch sử"}[i],()->go(k));
            nav[i].setCompoundDrawablesWithIntrinsicBounds(0,new int[]{R.drawable.lv_cloud,R.drawable.lv_folder,R.drawable.lv_past}[i],0,0);
            nav[i].setPadding(0,dp(5),0,dp(5));
            nav[i].setTextSize(13);
            nav[i].setMinHeight(dp(62));nav[i].setMinimumHeight(dp(62));
        }
        setContentView(shell);go(0);
    }
    void showDevice(){
        lines(device,identity.name(),"Mã thiết bị: "+identity.code());
    }
    protected void onStart(){
        super.onStart();showDevice();SyncService.visible=true;SyncService.dirty=true;start();update.run();
    }
    protected void onStop(){SyncService.visible=false;handler.removeCallbacks(update);super.onStop();}
    void render(){
        String notice=SyncService.pairingMessage;
        boolean showing=SystemClock.elapsedRealtime()<SyncService.pairingUntil;
        pairing.setVisibility(showing?View.VISIBLE:View.GONE);
        if(showing&&!notice.contentEquals(pairing.getText())){
            pairing.setText(notice);
            boolean ok=notice.startsWith("Đã ghép");
            boolean waiting=SyncService.pairing||notice.startsWith("Đã quét");
            pairing.setTextColor(Color.parseColor(ok?"#11633D":waiting?"#07579A":"#992222"));
            pairing.setBackground(round(Color.parseColor(ok?"#DDF6E9":waiting?"#DAEDFF":"#FCE6E6"),0,0,12));
        }
        scanButton.setEnabled(!SyncService.pairing&&!prefs.contains("invite"));
        var transfer=SyncService.transfer;
        boolean active=transfer!=null&&SyncService.status.startsWith("Đang sao lưu");
        boolean online=SyncService.contact>0&&SystemClock.elapsedRealtime()-SyncService.contact<12000;
        lines(vault,prefs.getString("vault","Máy tính")+(online?"  🟢":""),online?"Đã kết nối qua LAN":prefs.contains("token")?"Chờ kết nối":"Quét QR để ghép nối");
        speed.setVisibility(active?View.VISIBLE:View.GONE);speed.setText(active?String.format(Locale.getDefault(),"⚡ %.1f MB/s",transfer.speed()/1048576d):"");
        status.setText((active?"Đang sao lưu  ·  "+transfer.done()+" / "+transfer.count()+" tệp ("+size(transfer.sent())+")":SyncService.status)
            +(SyncService.backgroundBlocked?"\nAndroid chưa cho phép chạy nền. Kiểm tra cài đặt pin.":""));
        String state=SyncService.status;
        boolean note=!active&&(state.startsWith("Kiểm tra")||state.startsWith("Thiếu")||state.startsWith("Chờ cắm")||state.startsWith("Đang đối")||SyncService.backgroundBlocked);
        connectionNote.setVisibility(note?View.VISIBLE:View.GONE);
        connectionNote.setText(status.getText());
        try{halted=new JSONObject(prefs.getString("edit:pause",prefs.getString("config","{}"))).optBoolean("paused");}catch(JSONException ignored){}
        if(halted){status.setText("Đã tạm dừng sao lưu");speed.setVisibility(View.GONE);}
        ring.invalidate();
        backup.setVisibility((active&&online)||(halted&&prefs.contains("token"))?View.VISIBLE:View.GONE);
        meter.setProgress(active?transfer.percent():SyncService.status.startsWith("Đã sao lưu")?100:0);
        Bitmap cover=active&&SyncService.allowed(this)?FolderCovers.image(transfer.album()):null;
        thumb.setVisibility(cover==null?View.GONE:View.VISIBLE);thumb.setImageBitmap(cover);
        liveCard.setVisibility(active&&online&&filter==0&&(day.isEmpty()||day.equals(fmt(transfer.start(),"dd/MM/yyyy")))?View.VISIBLE:View.GONE);
        if(active){
            lines(live,"Đang đồng bộ lên "+prefs.getString("vault","PC")+"  ·  Còn "+transfer.remaining()+" mục",
                "Bắt đầu "+fmt(transfer.start(),"HH:mm")+"  ·  "+speed.getText());
            liveMeter.setProgress(transfer.percent());
        }
        if(tab==2)logPage();
        grant.setVisibility(SyncService.allowed(this)?View.GONE:View.VISIBLE);
        if(!showing&&prefs.contains("token")&&!SyncService.allowed(this)&&!prefs.getBoolean("asked",false)){
            prefs.edit().putBoolean("asked",true).apply();permissions();
        }
        String raw=prefs.getString("config","{}");
        String key=raw+FolderCovers.version()+SyncService.allowed(this)+prefs.getAll().entrySet().stream().filter(e->e.getKey().startsWith("edit:")).collect(java.util.stream.Collectors.toList());
        if(key.equals(rendered))return;
        rendered=key;
        albums.removeAllViews();
        try{
            JSONObject config=new JSONObject(raw);
            boolean paused=new JSONObject(prefs.getString("edit:pause",raw)).optBoolean("paused");
            halted=paused;
            pause.setTextColor(Color.WHITE);
            pause.setBackground(round(paused?0xff0b6fd6:0xfff59e0b,0,0,10));
            pause.setCompoundDrawableTintList(android.content.res.ColorStateList.valueOf(Color.WHITE));
            pause.setText(paused?"Tiếp tục":"Tạm dừng");
            icon(pause,paused?R.drawable.lv_cloud:R.drawable.lv_pause);
            JSONArray rows=config.optJSONArray("albums");
            if(!profile.equals(config.optString("id"))){draft.clear();profile=config.optString("id");}
            drawFolders(rows,config.optJSONObject("remaining"));
        }catch(JSONException ignored){}
    }

    GradientDrawable round(int fill,int edge,int stroke,int radius){
        GradientDrawable shape=new GradientDrawable();
        shape.setColor(fill);shape.setCornerRadius(dp(radius));
        if(stroke>0)shape.setStroke(dp(stroke),edge);
        return shape;
    }
    boolean pending(JSONObject a)throws JSONException{
        return new JSONObject(prefs.getString("edit:"+a.getString("id"),a.toString())).getBoolean("selected");
    }
    void selectAll(){
        try{
            JSONArray rows=new JSONObject(prefs.getString("config","{}")).getJSONArray("albums");
            boolean on=all.getText().equals("Chọn tất cả");
            draft.clear();
            for(int i=0;i<rows.length();i++){
                JSONObject a=rows.getJSONObject(i);
                if(pending(a)!=on)draft.put(a.getString("id"),on);
            }
            rendered=null;render();
        }catch(JSONException ignored){}
    }
    void saveFolders(){
        try{
            JSONObject config=new JSONObject(prefs.getString("config","{}"));
            if(!profile.equals(config.optString("id")))return;
            SharedPreferences.Editor edit=prefs.edit();
            for(var e:draft.entrySet())edit.putString("edit:"+e.getKey(),new JSONObject()
                .put("revision",config.getInt("revision")).put("album",e.getKey()).put("selected",e.getValue()).toString());
            edit.apply();draft.clear();rendered=null;render();
            start();go(0);
        }catch(JSONException ignored){}
    }
    TextView caption(LinearLayout tile,String text,int size){
        TextView t=label(tile,text,size);
        t.setPadding(0,dp(2),0,0);t.setSingleLine(true);t.setEllipsize(TextUtils.TruncateAt.END);
        return t;
    }
    void drawFolders(JSONArray rows,JSONObject counts)throws JSONException{
        int count=rows==null?0:rows.length(),selected=0;
        all.setVisibility(count==0?View.GONE:View.VISIBLE);
        save.setVisibility(count==0?View.GONE:View.VISIBLE);
        pcInfo.setText("PC đã ghép có thể xem ảnh thu nhỏ khi mở quản lý.\n"+prefs.getString("vault","Chưa ghép nối"));
        totalSize.setText("");selection.setProgress(0);
        if(count==0){choice.setText("");folderInfo.setText("Thư mục sao lưu");preview.removeAllViews();summary.setText("Chưa có thư mục được cấp quyền.");return;}
        int cols=Math.max(2,(getResources().getConfiguration().screenWidthDp-24)/170);
        long bytes=0,savedBytes=0;int savedCount=0;
        preview.removeAllViews();
        LinearLayout row=null;
        int blue=Color.rgb(0,101,195);
        for(int i=0;i<count;i++){
            if(i%cols==0){row=new LinearLayout(this);albums.addView(row);}
            JSONObject a=rows.getJSONObject(i);
            String id=a.getString("id"),path=a.getString("name");
            boolean current=pending(a),on=draft.getOrDefault(id,current);
            if(on){selected++;bytes+=a.getLong("bytes");}
            if(current){savedCount++;savedBytes+=a.getLong("bytes");}
            LinearLayout tile=column();
            LinearLayout.LayoutParams layout=new LinearLayout.LayoutParams(0,-2,1);
            layout.setMargins(dp(5),dp(6),dp(5),dp(6));row.addView(tile,layout);
            tile.setPadding(dp(10),dp(10),dp(10),dp(10));
            tile.setBackground(round(Color.WHITE,on?blue:0xffdfe6ee,on?2:1,13));
            FrameLayout photo=new FrameLayout(this);
            tile.addView(photo,new LinearLayout.LayoutParams(-1,dp(110)));
            photo.setBackground(round(0xffe4ebf3,0,0,9));photo.setClipToOutline(true);
            Bitmap bitmap=SyncService.allowed(this)?FolderCovers.image(id):null;
            ImageView img=new ImageView(this);
            if(bitmap!=null){img.setImageBitmap(bitmap);img.setScaleType(ImageView.ScaleType.CENTER_CROP);}
            else {img.setImageResource(android.R.drawable.ic_menu_gallery);img.setScaleType(ImageView.ScaleType.CENTER);}
            photo.addView(img,new FrameLayout.LayoutParams(-1,-1));
            TextView mark=new TextView(this);
            mark.setGravity(Gravity.CENTER);mark.setTextColor(Color.WHITE);mark.setText(on?"✓":"");
            mark.setBackground(round(on?blue:0xeaffffff,on?Color.WHITE:0xff64809c,2,14));
            FrameLayout.LayoutParams pos=new FrameLayout.LayoutParams(dp(23),dp(23),Gravity.TOP|Gravity.END);
            pos.setMargins(0,dp(4),dp(4),0);photo.addView(mark,pos);
            String name=new java.io.File(path).getName();
            caption(tile,name.isEmpty()?"Thư mục gốc":name,15).setTypeface(Typeface.DEFAULT_BOLD);
            JSONObject stats=counts==null?null:counts.optJSONObject(id);
            int remaining=stats==null?a.getInt("count"):stats.optInt("count");
            boolean estimated=stats==null||stats.optBoolean("estimated");
            boolean complete=!estimated&&remaining==0;
            String progress=complete?"Đã sao lưu toàn bộ":estimated&&remaining==0?"Chờ đối chiếu":
                "Còn "+(estimated?"≈ ":"")+String.format("%,d",remaining)+" mục";
            if(remaining>0){
                LinearLayout countRow=row(tile);
                TextView left=caption(countRow,"Còn",13);left.setTextColor(muted);expand(left);
                TextView right=caption(countRow,(estimated?"≈ ":"")+String.format("%,d",remaining),13);
                right.setTextColor(muted);
            }else{
                TextView countLabel=caption(tile,progress,12);
                countLabel.setTextColor(complete?0xff107653:muted);
                if(complete&&on){
                    photo.setForeground(round(Color.TRANSPARENT,0xff21b96a,2,9));
                    TextView badge=caption(tile,"✓  Đã chọn",11);
                    badge.setBackground(round(blue,0,0,12));badge.setTextColor(Color.WHITE);
                    badge.setPadding(dp(8),dp(2),dp(8),dp(2));
                    badge.setLayoutParams(new LinearLayout.LayoutParams(-2,-2));
                }
            }
            if(current&&bitmap!=null&&preview.getChildCount()<3){
                ImageView mini=new ImageView(this);mini.setImageBitmap(bitmap);
                mini.setBackground(round(Color.WHITE,0,0,6));mini.setClipToOutline(true);
                preview.addView(mini,dp(24),dp(24));
            }
            String detail=id+"\n"+progress+" · Tổng "+a.getInt("count")+" mục · "+size(a.getLong("bytes"));
            tile.setTooltipText(detail);
            tile.setContentDescription(path+", "+progress+", "+(on?"đã chọn":"chưa chọn"));
            tile.setOnClickListener(v->{
                if(current==on)draft.put(id,!on);else draft.remove(id);
                rendered=null;render();
            });
        }
        for(int j=count%cols;j>0&&j<cols;j++)row.addView(new View(this),new LinearLayout.LayoutParams(0,1,1));
        all.setText(selected==count?"Bỏ chọn tất cả":"Chọn tất cả");
        save.setEnabled(!draft.isEmpty());save.setAlpha(draft.isEmpty()?0.55f:1);
        summary.setText("Đã chọn "+selected+"/"+count+" thư mục");
        totalSize.setText(size(bytes));selection.setMax(count);selection.setProgress(selected);
        lines(choice,"Đã chọn "+selected+" thư mục","Tổng "+size(bytes));
        lines(folderInfo,"Thư mục sao lưu","Đã chọn "+savedCount+"/"+count+"  ·  "+size(savedBytes));
    }
}
