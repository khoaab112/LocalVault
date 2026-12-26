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
import androidx.recyclerview.widget.GridLayoutManager;
import androidx.recyclerview.widget.RecyclerView;

import org.json.*;
import java.util.*;
import static android.Manifest.permission.*;

public class MainActivity extends Activity {
    SharedPreferences prefs;
    DeviceIdentity identity;
    TextView device;
    TextView vault,status;
    Button pause,grant,scanButton,save,all;
    Button usbProgressButton;
    TextView usbBadge, wifiBadge; Button transportSelect;
    LinearLayout backupControls;
    void usbProgressSetup(){
        var intent=new Intent(Intent.ACTION_OPEN_DOCUMENT_TREE)
            .putExtra(android.provider.DocumentsContract.EXTRA_INITIAL_URI,
                android.provider.DocumentsContract.buildDocumentUri("com.android.externalstorage.documents",UsbProgress.TREE))
            .addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION|Intent.FLAG_GRANT_WRITE_URI_PERMISSION|Intent.FLAG_GRANT_PERSISTABLE_URI_PERMISSION);
        startActivityForResult(intent,73);
    }
    TextView pairing,summary;
    final Map<String,Boolean> draft=new LinkedHashMap<>();
    String profile="";
    LinearLayout albums,foldersHost;
    RecyclerView foldersRecycler;
    GridLayoutManager foldersLayoutManager;
    FolderAdapter foldersAdapter;
    final List<FolderRow> folderRows=new ArrayList<>();
    int editSeq=0,lastEditSeq=-1,lastCoverVer=-1;
    String lastFoldersRaw="",lastUsbPending="",lastUsbError="";
    boolean lastHasPerm=false;
    static final class FolderRow {
        final String id,path,name,progress,detail,countRight;
        final long bytes;
        final int totalCount;
        final boolean current,complete;
        FolderRow(String id,String path,String name,long bytes,int totalCount,boolean current,boolean complete,String progress,String countRight,String detail){
            this.id=id;this.path=path;this.name=name;this.bytes=bytes;this.totalCount=totalCount;
            this.current=current;this.complete=complete;this.progress=progress;this.countRight=countRight;this.detail=detail;
        }
    }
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
        startService(new Intent(this,SyncService.class));
    }
    AlertDialog usbDialog;
    UsbChannel.Request shown;
    void showRequest(){
        var request=UsbChannel.pending;
        if(request==shown)return;
        if(usbDialog!=null)usbDialog.dismiss();
        shown=request;
        if(request!=null)usbDialog=new AlertDialog.Builder(this).setTitle("Kết nối USB")
            .setMessage(request.prompt()).setCancelable(false)
            .setPositiveButton("Cho phép",(d,w)->UsbChannel.answer(request,true))
            .setNegativeButton("Từ chối",(d,w)->UsbChannel.answer(request,false)).show();
    }
    @Override protected void onActivityResult(int request,int result,Intent data){
        super.onActivityResult(request,result,data);
        if(request==73 && result==RESULT_OK && data!=null){
            try{
                var tree=data.getData();
                if(!UsbProgress.validTree(tree))throw new IllegalArgumentException();
                getContentResolver().takePersistableUriPermission(tree,Intent.FLAG_GRANT_READ_URI_PERMISSION|Intent.FLAG_GRANT_WRITE_URI_PERMISSION);
                prefs.edit().putString("usbTree",tree.toString()).apply();
                if(Build.VERSION.SDK_INT>=33 && checkSelfPermission(POST_NOTIFICATIONS)!=0)
                    requestPermissions(new String[]{POST_NOTIFICATIONS},3);
                start();
            }catch(Exception ex){Toast.makeText(this,"Hãy cấp quyền đúng thư mục Download/LocalVault",Toast.LENGTH_LONG).show();}
            return;
        }
        String qr=request==42&&result==RESULT_OK&&data!=null?data.getStringExtra("qr"):null;
        if(qr!=null){
            SyncService.pairingMessage="Đã quét QR · Đang kết nối với PC";
            SyncService.pairingUntil=SystemClock.elapsedRealtime()+15000;
            prefs.edit().putString("invite",qr).apply();
            start();
        }
    }
    boolean cableConfig(){
        return !UsbChannel.session.isEmpty() || prefs.contains("usbTrusted") && !prefs.contains("token");
    }
    String configText(){return prefs.getString(cableConfig()?"usbConfig":"config","{}");}
    boolean sendCable(JSONObject config,Map<String,Boolean> changes,boolean paused)throws JSONException{
        if(!prefs.contains("usbTree")){usbProgressButton.performClick();return false;}
        if(!prefs.contains("usbTrusted")||!config.has("revision")){
            Toast.makeText(this,"Chờ PC xác nhận và gửi cấu hình USB.",Toast.LENGTH_LONG).show();
            return false;
        }
        if(prefs.contains("usbPending")){
            Toast.makeText(this,"Đang chờ PC xác nhận lựa chọn trước.",Toast.LENGTH_SHORT).show();
            return false;
        }
        long seq=Math.max(config.optLong("ack"),prefs.getLong("usbSeq",0))+1;
        JSONObject command=new JSONObject().put("seq",seq).put("revision",config.getInt("revision"))
            .put("paused",paused).put("selections",new JSONObject(changes));
        prefs.edit().putLong("usbSeq",seq).putString("usbPending",command.toString()).remove("usbError").apply();
        editSeq++;
        start();return true;
    }
    void change(String album,boolean value){
        try{
            JSONObject c=parsedConfig(configText());
            if(cableConfig() && album==null){sendCable(c,Collections.emptyMap(),value);return;}
            JSONObject edit=new JSONObject().put("revision",c.optInt("revision"));
            if(album==null)edit.put("paused",value);
            else edit.put("album",album).put("selected",value);
            prefs.edit().putString("edit:"+(album==null?"pause":album),edit.toString()).apply();
            editSeq++;
            start();
        }catch(JSONException ignored){}
    }

    public void onCreate(Bundle state){
        super.onCreate(state);
        prefs=getSharedPreferences("vault",MODE_PRIVATE);
        identity=new DeviceIdentity(this);
        build();
        if(Build.VERSION.SDK_INT>=30){
            WindowInsetsController ctrl=getWindow().getInsetsController();
            if(ctrl!=null)ctrl.setSystemBarsAppearance(
                WindowInsetsController.APPEARANCE_LIGHT_STATUS_BARS|WindowInsetsController.APPEARANCE_LIGHT_NAVIGATION_BARS,
                WindowInsetsController.APPEARANCE_LIGHT_STATUS_BARS|WindowInsetsController.APPEARANCE_LIGHT_NAVIGATION_BARS);
        }else{
            getWindow().getDecorView().setSystemUiVisibility(View.SYSTEM_UI_FLAG_LIGHT_STATUS_BAR|View.SYSTEM_UI_FLAG_LIGHT_NAVIGATION_BAR);
        }
        if(state!=null){
            filter=state.getInt("filter",0);
            day=state.getString("day","");
            go(state.getInt("tab",0));
        }
    }
    @Override protected void onSaveInstanceState(Bundle out){
        super.onSaveInstanceState(out);
        out.putInt("tab",tab);
        out.putInt("filter",filter);
        out.putString("day",day);
    }
    void rename(){
        LinearLayout card=column();
        card.setBackground(round(Color.WHITE,0,0,20));
        card.setPadding(dp(22),dp(22),dp(22),dp(18));
        TextView heading=title(card,"Đổi tên thiết bị",20);
        heading.setPadding(0,0,0,dp(8));
        TextView desc=label(card,"Để trống để dùng tên trong cài đặt Android.\nMã thiết bị sẽ giữ nguyên.",14);
        desc.setTextColor(muted);
        desc.setLineSpacing(dp(3),1);
        desc.setPadding(0,0,0,dp(16));
        LinearLayout box=column();
        box.setBackground(round(0xfff8fafc,0xffcbd5e1,1,12));
        box.setPadding(dp(14),dp(8),dp(12),dp(10));
        card.addView(box,new LinearLayout.LayoutParams(-1,-2));
        TextView fieldLabel=label(box,"Tên thiết bị",12);
        fieldLabel.setTextColor(0xff64748b);
        fieldLabel.setPadding(0,0,0,dp(2));
        LinearLayout inputRow=row(box);
        EditText input=new EditText(this);
        input.setSingleLine(true);
        input.setBackground(null);
        input.setPadding(0,dp(2),dp(8),0);
        input.setTextSize(16);
        input.setTextColor(ink);
        input.setHintTextColor(0xff94a3b8);
        input.setFilters(new android.text.InputFilter[]{new android.text.InputFilter.LengthFilter(48)});
        String alias=prefs.getString("deviceAlias","");
        input.setText(alias);
        input.setHint(identity.systemName());
        input.setSelection(alias.length());
        expand(input);
        inputRow.addView(input);
        ImageView pen=new ImageView(this);
        var penIcon=getDrawable(R.drawable.lv_edit).mutate();
        penIcon.setTint(0xff475569);
        pen.setImageDrawable(penIcon);
        inputRow.addView(pen,dp(18),dp(18));
        LinearLayout actions=row(card);
        actions.setGravity(Gravity.END);
        actions.setPadding(0,dp(20),0,0);
        AlertDialog dialog=new AlertDialog.Builder(this).setView(card).create();
        Button cancel=new Button(this);
        cancel.setText("Hủy");
        cancel.setAllCaps(false);
        cancel.setTextSize(15);
        cancel.setTypeface(Typeface.DEFAULT_BOLD);
        cancel.setTextColor(0xff475569);
        cancel.setBackgroundColor(Color.TRANSPARENT);
        cancel.setElevation(0);cancel.setStateListAnimator(null);
        cancel.setPadding(dp(16),0,dp(16),0);
        cancel.setOnClickListener(v->dialog.dismiss());
        actions.addView(cancel,new LinearLayout.LayoutParams(-2,dp(42)));
        Button confirm=new Button(this);
        confirm.setText("Lưu");
        confirm.setAllCaps(false);
        confirm.setTextSize(15);
        confirm.setTypeface(Typeface.DEFAULT_BOLD);
        confirm.setTextColor(Color.WHITE);
        confirm.setBackground(round(0xff2563eb,0,0,22));
        confirm.setElevation(0);confirm.setStateListAnimator(null);
        confirm.setPadding(dp(26),0,dp(26),0);
        confirm.setOnClickListener(v->{
            prefs.edit().putString("deviceAlias",input.getText().toString().trim()).apply();
            showDevice();
            start();
            dialog.dismiss();
        });
        LinearLayout.LayoutParams saveLp=new LinearLayout.LayoutParams(-2,dp(42));
        saveLp.leftMargin=dp(8);
        actions.addView(confirm,saveLp);
        dialog.show();
        if(dialog.getWindow()!=null){
            dialog.getWindow().setBackgroundDrawable(new android.graphics.drawable.ColorDrawable(Color.TRANSPARENT));
            dialog.getWindow().clearFlags(WindowManager.LayoutParams.FLAG_NOT_FOCUSABLE|WindowManager.LayoutParams.FLAG_ALT_FOCUSABLE_IM);
            dialog.getWindow().setSoftInputMode(WindowManager.LayoutParams.SOFT_INPUT_STATE_VISIBLE);
        }
        input.requestFocus();
    }
    final int blue=0xff106ec8,ink=0xff172535,muted=0xff637389;
    LinearLayout[] pages=new LinearLayout[4];
    Button[] nav=new Button[4],filters=new Button[4];
    LibraryTabView libraryTab;
    LinearLayout footer,events,preview;
    TextView choice,folderInfo,speed,stats,live;
    ImageView thumb;
    FrameLayout backupPreview;
    TextView more,remainingLabel,phase,percent;
    LinearLayout progressLine;
    ProgressBar meter,spinner;

    boolean pendingWifiResume(){
        try{
            String edit=prefs.getString("edit:pause",null);
            return edit!=null && !new JSONObject(edit).getBoolean("paused");
        }catch(JSONException ignored){return false;}
    }

    void backupAction(){
        if(pendingWifiResume()){
            try{
                JSONObject edit=new JSONObject(prefs.getString("edit:pause","{}"));
                edit.put("paused",true).put("cancelResume",true);
                prefs.edit().putString("edit:pause",edit.toString()).apply();
                start();render();
            }catch(JSONException ignored){}
            return;
        }
        if(!cableConfig()||!prefs.contains("usbPending")){change(null,!halted);render();return;}
        synchronized(prefs){
        try{
            JSONObject old=new JSONObject(prefs.getString("usbPending","{}"));
            if(old.has("cancelSequence"))return;
            long previous=old.getLong("seq");
            JSONObject cancel=new JSONObject().put("seq",previous+1).put("cancelSequence",previous)
                .put("revision",old.getInt("revision")).put("paused",new JSONObject(configText()).getBoolean("paused"))
                .put("selections",new JSONObject());
            prefs.edit().putLong("usbSeq",previous+1).putString("usbPending",cancel.toString()).apply();
            start();render();
        }catch(JSONException ignored){Toast.makeText(this,"Hãy đồng bộ lại với PC",Toast.LENGTH_SHORT).show();}
    }

    }
    String pausedRemaining(JSONObject config)throws JSONException{
        JSONArray albums=config.optJSONArray("albums");
        JSONObject stats=config.optJSONObject("remaining");
        if(albums==null||stats==null)return "";
        int sum=0;boolean estimate=false,any=false;
        for(int i=0;i<albums.length();i++){
            JSONObject a=albums.getJSONObject(i);
            if(!a.optBoolean("selected"))continue;
            JSONObject n=stats.optJSONObject(a.getString("id"));
            if(n==null)return "";
            if(n.optBoolean("mismatch"))return "Cần đối chiếu lại";
            any=true;sum+=n.getInt("count");estimate|=n.optBoolean("estimated");
        }
        if(any && sum==0 && (!estimate || cableConfig()))return "Đã sao lưu toàn bộ";
        return any?String.format(Locale.forLanguageTag("vi-VN"),"Còn "+(estimate?"≈ ":"")+"%,d mục",sum):"";
    }
    Stripes liveMeter,dlStripes;
    LinearLayout backup,downloadCard,dlActions,offlineBanner;
    TextView dlStatus,dlStats,offlineSubtitle;
    Button dlToggle,dlCancel,dlRetry,offlineRetryBtn;
    Switch receiveToggle;
    boolean halted;
    Ring ring;
    TextView connectionNote;
    Button date;
    int tab,filter;
    String day="",lastEvents="";
    ScrollView[] scrolls=new ScrollView[4];
    FrameLayout storageHost;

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
        if(tab==2&&index!=2&&!draft.isEmpty()){draft.clear();updateFolderSummary();if(foldersAdapter!=null)foldersAdapter.notifyDataSetChanged();}
        tab=index;
        int[] icons={R.drawable.lv_cloud,R.drawable.lv_library,R.drawable.lv_folder,R.drawable.lv_past};
        for(int i=0;i<4;i++){
            View pane = i == 1 ? storageHost : (i == 2 ? foldersHost : scrolls[i]);
            pane.setVisibility(i==index?View.VISIBLE:View.GONE);
            nav[i].setCompoundDrawableTintList(android.content.res.ColorStateList.valueOf(i==index?blue:muted));nav[i].setTextColor(i==index?blue:muted);
            nav[i].setBackgroundColor(Color.WHITE);
            var symbol=getDrawable(icons[i]).mutate();
            symbol.setTint(i==index?blue:muted);
            android.graphics.drawable.LayerDrawable pill=new android.graphics.drawable.LayerDrawable(
                new android.graphics.drawable.Drawable[]{round(i==index?0xffe8f4ff:Color.WHITE,0,0,18),symbol});
            pill.setLayerInset(1,dp(14),dp(3),dp(14),dp(3));
            pill.setBounds(0,0,dp(52),dp(29));
            nav[i].setCompoundDrawableTintList(null);
            nav[i].setCompoundDrawables(null,pill,null,null);
            nav[i].setSelected(i==index);
        }
        footer.setVisibility(index==2?View.VISIBLE:View.GONE);
        if(index==1 && libraryTab!=null)libraryTab.onTabShown();
        render();
    }
    @Override public void onBackPressed(){
        if(tab==1 && libraryTab!=null && libraryTab.handleBack())return;
        if(tab!=0)go(0);else super.onBackPressed();
    }
    String size(long n){return android.text.format.Formatter.formatShortFileSize(this,n);}
    private final java.text.SimpleDateFormat dayDateFmt=new java.text.SimpleDateFormat("dd/MM/yyyy",Locale.getDefault());
    private final java.text.SimpleDateFormat timeDateFmt=new java.text.SimpleDateFormat("HH:mm",Locale.getDefault());
    String fmt(long time,String pattern){
        if("dd/MM/yyyy".equals(pattern))return dayDateFmt.format(new Date(time));
        if("HH:mm".equals(pattern))return timeDateFmt.format(new Date(time));
        return new java.text.SimpleDateFormat(pattern,Locale.getDefault()).format(new Date(time));
    }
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
    TextView routeBadge(LinearLayout parent,String name){
        TextView b=caption(parent,name,11);b.setGravity(Gravity.CENTER);
        b.setPadding(dp(8),dp(2),dp(8),dp(2));
        b.setCompoundDrawablePadding(dp(4));
        LinearLayout.LayoutParams lp=new LinearLayout.LayoutParams(dp(68),dp(24));lp.bottomMargin=dp(4);b.setLayoutParams(lp);
        return b;
    }
    void chooseTransport(){
        boolean usb=!UsbChannel.session.isEmpty();
        boolean wifi=SyncService.contact>0&&SystemClock.elapsedRealtime()-SyncService.contact<12000&&prefs.contains("token");
        if(!usb&&!wifi)return;
        String current=prefs.getString("transport",usb?"USB":"Wi-Fi");
        if(current.equals("USB")&&!usb&&wifi)current="Wi-Fi";
        if(current.equals("Wi-Fi")&&!wifi&&usb)current="USB";
        LinearLayout menu=column();
        menu.setBackground(round(Color.WHITE,0xffe2e8f0,1,14));
        menu.setElevation(dp(10));
        menu.setClipToOutline(true);
        PopupWindow popup=new PopupWindow(menu,dp(210),-2,true);
        popup.setBackgroundDrawable(new android.graphics.drawable.ColorDrawable(Color.TRANSPARENT));
        popup.setElevation(dp(10));
        popup.setOutsideTouchable(true);
        String activeMode=current;
        Runnable[] builders=new Runnable[2];
        String[] names={"USB","Wi-Fi"};
        int[] icons={R.drawable.lv_usb,R.drawable.lv_wifi};
        boolean[] avail={usb,wifi};
        for(int i=0;i<2;i++){
            if(i>0)divider(menu);
            String mode=names[i];
            boolean selected=mode.equals(activeMode);
            boolean enabled=avail[i];
            LinearLayout item=row(menu);
            item.setPadding(dp(14),dp(12),dp(14),dp(12));
            if(selected)item.setBackgroundColor(0xffecfdf5);
            TextView check=new TextView(this);
            check.setText(selected?"✓":"");
            check.setTextSize(17);
            check.setTypeface(Typeface.DEFAULT_BOLD);
            check.setTextColor(0xff10b981);
            check.setGravity(Gravity.CENTER);
            item.addView(check,new LinearLayout.LayoutParams(dp(24),-2));
            ImageView sym=new ImageView(this);
            var d=getDrawable(icons[i]).mutate();
            d.setTint(selected?0xff10b981:enabled?0xff475569:0xff94a3b8);
            sym.setImageDrawable(d);
            LinearLayout.LayoutParams symLp=new LinearLayout.LayoutParams(dp(19),dp(19));
            symLp.leftMargin=dp(6);symLp.rightMargin=dp(10);
            item.addView(sym,symLp);
            LinearLayout textCol=column();
            expand(textCol);
            item.addView(textCol);
            TextView nameView=label(textCol,mode,15);
            nameView.setPadding(0,0,0,0);
            nameView.setTypeface(selected?Typeface.DEFAULT_BOLD:Typeface.DEFAULT);
            nameView.setTextColor(enabled?ink:0xff94a3b8);
            if(selected){
                TextView sub=label(textCol,"Đang hoạt động",12);
                sub.setPadding(0,dp(1),0,0);
                sub.setTextColor(0xff197044);
            }else if(!enabled){
                TextView sub=label(textCol,"Chưa kết nối",12);
                sub.setPadding(0,dp(1),0,0);
                sub.setTextColor(0xff94a3b8);
            }
            if(enabled){
                item.setOnClickListener(v->{popup.dismiss();setTransport(mode);});
            }
        }
        popup.showAsDropDown(transportSelect,transportSelect.getWidth()-dp(210),dp(6));
    }
    void setTransport(String mode){
        prefs.edit().putString("transport",mode).putString("wifiSession",mode.equals("Wi-Fi")?UsbChannel.session:"").apply();
        SyncService.dirty=true;render();
    }
    void routeState(TextView view,String name,int iconRes,boolean available){
        String key=name+"|"+available;
        if(key.equals(view.getTag()))return;
        view.setTag(key);
        view.setText(name);
        int fg=available?0xff197044:muted;
        view.setTextColor(fg);
        view.setBackground(round(available?0xffe7f7ed:0xfff0f2f5,available?0xffa9d8b7:0xffd5dae0,1,18));
        var d=getDrawable(iconRes).mutate();
        d.setTint(fg);
        d.setBounds(0,0,dp(13),dp(13));
        view.setCompoundDrawablesRelative(d,null,null,null);
    }
    void lines(TextView t,String first,String second){
        String key=first+"\0"+second;
        if(key.equals(t.getTag()))return;
        t.setTag(key);
        android.text.SpannableString value=new android.text.SpannableString(first+"\n"+second);
        value.setSpan(new android.text.style.StyleSpan(Typeface.BOLD),0,first.length(),33);
        value.setSpan(new android.text.style.ForegroundColorSpan(muted),first.length()+1,value.length(),33);
        value.setSpan(new android.text.style.RelativeSizeSpan(.85f),first.length()+1,value.length(),33);
        t.setTextColor(ink);t.setTextSize(16);t.setLineSpacing(dp(2),1);t.setText(value);
    }
    class Stripes extends View {
        final Paint paint=new Paint(Paint.ANTI_ALIAS_FLAG);
        final Path mask=new Path();
        LinearGradient shader;
        float shaderEnd=-1;
        float percent,from,target;
        long changed;
        boolean animated=true;
        Stripes(){super(MainActivity.this);}
        void setAnimated(boolean on){
            if(animated!=on){animated=on;if(on)invalidate();}
        }
        void setProgress(int n){
            float next=Math.max(0,Math.min(100,n));
            if(next==target)return;
            from=next<percent?next:percent;
            target=next;
            changed=SystemClock.uptimeMillis();
            invalidate();
        }
        protected void onDraw(Canvas c){
            int w=getWidth(),h=getHeight();
            paint.setColor(0xffe3eaf1);c.drawRoundRect(0,0,w,h,h/2f,h/2f,paint);
            percent=from+(target-from)*Math.min(1f,(SystemClock.uptimeMillis()-changed)/450f);
            float end=w*percent/100f;
            if(percent>0)end=Math.max(end,dp(4));
            c.save();
            mask.reset();
            mask.addRoundRect(0,0,end,h,h/2f,h/2f,Path.Direction.CW);
            c.clipPath(mask);
            float gradEnd=Math.max(1,end);
            if(shader==null||Math.abs(gradEnd-shaderEnd)>1f){
                shaderEnd=gradEnd;
                shader=new LinearGradient(0,0,gradEnd,0,0xff13b98b,blue,Shader.TileMode.CLAMP);
            }
            paint.setShader(shader);
            c.drawRect(0,0,end,h,paint);paint.setShader(null);
            float pitch=dp(16);paint.setStrokeWidth(dp(5));paint.setColor(0x59ffffff);
            float phaseOffset=animated?pitch*(SystemClock.uptimeMillis()%700)/700f:0f;
            for(float x=phaseOffset-pitch;x<end+h;x+=pitch)c.drawLine(x,h,x+h,0,paint);
            c.restore();
            if(animated && isShown())postInvalidateDelayed(32);
        }
    }
    class Ring extends View {
        private final Paint paint=new Paint(Paint.ANTI_ALIAS_FLAG);
        private boolean moving;
        Ring(){
            super(MainActivity.this);
            paint.setStyle(Paint.Style.STROKE);
            paint.setStrokeWidth(Math.max(1f,1.6f*getResources().getDisplayMetrics().density));
            paint.setStrokeCap(Paint.Cap.ROUND);
        }
        void running(boolean active){
            if(moving!=active){moving=active;invalidate();}
        }
        protected void onDraw(Canvas canvas){
            float r=Math.min(getWidth(),getHeight())/2f, edge=paint.getStrokeWidth();
            paint.setColor(moving?0xff2365de:0xff8d9eb4);
            canvas.save();
            if(moving)canvas.rotate((SystemClock.uptimeMillis()%1800)*.2f,r,r);
            if(moving){
                paint.setStrokeWidth(dp(3));
                canvas.drawArc(edge,edge,2*r-edge,2*r-edge,90,124,false,paint);
                paint.setColor(0xff18b582);
                canvas.drawArc(edge,edge,2*r-edge,2*r-edge,218,190,false,paint);
                paint.setStrokeWidth(dp(2));paint.setColor(0xff2365de);
            }else for(int i=0;i<12;i++)canvas.drawArc(edge,edge,2*r-edge,2*r-edge,i*30,6,false,paint);
            canvas.restore();
            canvas.drawLine(r,r*.55f,r,r*1.44f,paint);
            canvas.drawLine(r,r*.55f,r*.62f,r*.95f,paint);
            canvas.drawLine(r,r*.55f,r*1.38f,r*.95f,paint);
            if(!moving && halted){
                paint.setStyle(Paint.Style.FILL);
                canvas.drawCircle(r*1.7f,r*1.7f,r*.34f,paint);
                paint.setColor(Color.WHITE);
                for(float x:new float[]{1.6f,1.8f})canvas.drawLine(r*x,r*1.59f,r*x,r*1.81f,paint);
                paint.setStyle(Paint.Style.STROKE);
            }
            if(moving && isShown())postInvalidateOnAnimation();
        }
    }
    void build(){
        LinearLayout shell=column();shell.setBackgroundColor(0xfff4f6fa);
        shell.setOnApplyWindowInsetsListener((v,in)->{
            if(Build.VERSION.SDK_INT>=30){
                Insets b=in.getInsets(WindowInsets.Type.systemBars()|WindowInsets.Type.displayCutout());
                v.setPadding(b.left,b.top,b.right,b.bottom);
            }else{
                v.setPadding(in.getSystemWindowInsetLeft(),in.getSystemWindowInsetTop(),in.getSystemWindowInsetRight(),in.getSystemWindowInsetBottom());
            }
            return in;
        });
        for(int i=0;i<4;i++){
            pages[i]=column();pages[i].setPadding(dp(12),dp(9),dp(12),i==1?dp(84):dp(12));
            if(i==2){
                foldersHost=pages[2];
                foldersHost.setPadding(dp(12),dp(9),dp(12),0);
                shell.addView(foldersHost,new LinearLayout.LayoutParams(-1,0,1));
            }else{
                scrolls[i]=new ScrollView(this);scrolls[i].addView(pages[i]);
                if(i==1){
                    storageHost=new FrameLayout(this);
                    storageHost.addView(scrolls[1],new FrameLayout.LayoutParams(-1,-1));
                    shell.addView(storageHost,new LinearLayout.LayoutParams(-1,0,1));
                }else{
                    shell.addView(scrolls[i],new LinearLayout.LayoutParams(-1,0,1));
                }
            }
        }
        libraryTab=new LibraryTabView(this,prefs,storageHost,scrolls[1],pages[1]);
        LinearLayout root=pages[0],top=row(root);
        ImageView logo=new ImageView(this);logo.setImageResource(R.drawable.localvault);top.addView(logo,dp(25),dp(25));
        TextView brand=title(top,"LocalVault Sync",21);brand.setPadding(dp(6),0,dp(6),0);expand(brand);
        scanButton=small(top,"Quét QR",this::scan);icon(scanButton,R.drawable.lv_qr);
        scanButton.setContentDescription("Quét QR ghép nối");
        pairing=label(root,"",15);pairing.setAccessibilityLiveRegion(View.ACCESSIBILITY_LIVE_REGION_POLITE);
        pairing.setPadding(dp(10),dp(10),dp(10),dp(10));
        grant=button(root,"Cấp quyền ảnh, video và vị trí gốc",this::permissions);

        offlineBanner=new LinearLayout(this);
        offlineBanner.setOrientation(LinearLayout.HORIZONTAL);
        offlineBanner.setGravity(Gravity.CENTER_VERTICAL);
        offlineBanner.setBackground(round(0xfffef3c7,0xfff5d08a,1,13));
        offlineBanner.setPadding(dp(12),dp(10),dp(10),dp(10));
        offlineBanner.setElevation(dp(1));
        offlineBanner.setVisibility(View.GONE);
        LinearLayout.LayoutParams obLp=new LinearLayout.LayoutParams(-1,-2);
        obLp.setMargins(dp(2),dp(6),dp(2),dp(4));
        FrameLayout offIconWrap=new FrameLayout(this);
        offIconWrap.setBackground(round(0xfffde68a,0,0,17));
        ImageView offIcon=new ImageView(this);
        offIcon.setImageResource(R.drawable.lv_wifi_off);
        offIconWrap.addView(offIcon,new FrameLayout.LayoutParams(dp(18),dp(18),Gravity.CENTER));
        LinearLayout.LayoutParams oiLp=new LinearLayout.LayoutParams(dp(34),dp(34));
        oiLp.rightMargin=dp(10);
        offlineBanner.addView(offIconWrap,oiLp);
        LinearLayout offTextCol=column();expand(offTextCol);offlineBanner.addView(offTextCol);
        TextView offTitle=title(offTextCol,"Không có kết nối",14);
        offTitle.setTextColor(0xff92400e);offTitle.setPadding(0,0,0,0);
        offlineSubtitle=label(offTextCol,"Mở LocalVault trên PC cùng Wi-Fi hoặc cắm cáp USB",12);
        offlineSubtitle.setTextColor(0xffa16207);offlineSubtitle.setPadding(0,dp(1),0,0);
        offlineRetryBtn=new Button(this);
        offlineRetryBtn.setText("Thử lại");
        offlineRetryBtn.setAllCaps(false);
        offlineRetryBtn.setTextSize(12);
        offlineRetryBtn.setTypeface(Typeface.DEFAULT_BOLD);
        offlineRetryBtn.setTextColor(0xff92400e);
        offlineRetryBtn.setBackground(round(Color.WHITE,0xffe8c170,1,10));
        offlineRetryBtn.setElevation(0);offlineRetryBtn.setStateListAnimator(null);
        offlineRetryBtn.setPadding(dp(11),0,dp(11),0);
        offlineRetryBtn.setMinWidth(0);offlineRetryBtn.setMinimumWidth(0);
        offlineRetryBtn.setOnClickListener(v->{
            SyncService.dirty=true;start();
            Toast.makeText(this,"Đang tìm kết nối PC…",Toast.LENGTH_SHORT).show();
        });
        LinearLayout.LayoutParams orLp=new LinearLayout.LayoutParams(-2,dp(34));
        orLp.leftMargin=dp(8);
        offlineBanner.addView(offlineRetryBtn,orLp);
        root.addView(offlineBanner,obLp);

        backup=card(root);
        backup.setElevation(dp(3));
        LinearLayout line=row(backup);
        line.setPadding(0,dp(4),0,dp(10));
        ring=new Ring();line.addView(ring,dp(44),dp(44));
        spinner=new ProgressBar(this);line.addView(spinner,dp(40),dp(40));
        LinearLayout center=column();line.addView(center);expand(center);center.setPadding(dp(9),0,dp(6),0);
        TextView heading=title(center,"Sao lưu",18);
        heading.setPadding(0,0,0,0);heading.setTextColor(0xff292c20);
        status=label(center,"",13);
        status.setTextColor(0xff646653);status.setPadding(0,dp(1),0,0);
        status.setSingleLine(false);
        remainingLabel=label(center,"",13);remainingLabel.setTextColor(0xff8494aa);
        thumb=new ImageView(this);thumb.setScaleType(ImageView.ScaleType.CENTER_CROP);
        thumb.setBackground(round(0xffeeefe9,0,0,3));thumb.setClipToOutline(true);
        backupPreview=new FrameLayout(this);line.addView(backupPreview,dp(64),dp(50));
        backupPreview.addView(thumb,-1,-1);
        more=new TextView(this);more.setTextSize(11);more.setTextColor(Color.WHITE);
        more.setPadding(dp(5),dp(2),dp(5),dp(2));more.setBackground(round(0xd7314054,Color.WHITE,1,15));
        backupPreview.addView(more,new FrameLayout.LayoutParams(-2,-2,Gravity.CENTER));
        meter=new ProgressBar(this,null,android.R.attr.progressBarStyleHorizontal);
        meter.setProgressTintList(android.content.res.ColorStateList.valueOf(0xff16b484));
        meter.setProgressBackgroundTintList(android.content.res.ColorStateList.valueOf(0xffe3e9f1));
        backup.addView(meter,-1,dp(14));
        progressLine=row(backup);phase=label(progressLine,"",13);expand(phase);percent=label(progressLine,"",13);
        LinearLayout bar=row(backup);backupControls=bar;bar.setPadding(0,dp(3),0,dp(5));
        pause=button(bar,"Tạm dừng",this::backupAction);
        icon(pause,R.drawable.lv_pause);

        downloadCard=card(root);
        downloadCard.setElevation(dp(3));
        downloadCard.setVisibility(View.GONE);
        LinearLayout dlHead=row(downloadCard);
        ImageView dlIcon=new ImageView(this);
        var dlDrawable=getDrawable(R.drawable.lv_phone).mutate();
        dlDrawable.setTint(0xff15803d);
        dlIcon.setImageDrawable(dlDrawable);
        LinearLayout.LayoutParams dlIconLp=new LinearLayout.LayoutParams(dp(26),dp(26));
        dlIconLp.rightMargin=dp(10);
        dlHead.addView(dlIcon,dlIconLp);
        LinearLayout dlTitleCol=column();expand(dlTitleCol);dlHead.addView(dlTitleCol);
        TextView dlHeading=title(dlTitleCol,"Tải về điện thoại",17);dlHeading.setPadding(0,0,0,0);
        TextView dlAlbumNote=label(dlTitleCol,"Lưu vào album LocalVault",12);
        dlAlbumNote.setTextColor(0xff15803d);dlAlbumNote.setPadding(0,dp(1),0,0);
        dlStatus=label(downloadCard,"",13);dlStatus.setTextColor(0xff475569);dlStatus.setPadding(0,dp(4),0,dp(4));
        dlStripes=new Stripes();
        downloadCard.addView(dlStripes,-1,dp(10));
        dlStats=label(downloadCard,"",12);dlStats.setTextColor(muted);dlStats.setPadding(0,dp(5),0,dp(4));
        dlActions=row(downloadCard);
        dlToggle=button(dlActions,"Tạm dừng",()->{
            var cur=DownloadWorker.live;
            if(cur==null)return;
            String act="paused".equals(cur.status())?"resume":"pause";
            DownloadWorker.requestControl(prefs,cur.jobId(),act);
            SyncService.dirty=true;start();render();
        });
        dlCancel=button(dlActions,"Hủy",()->{
            var cur=DownloadWorker.live;
            if(cur==null)return;
            DownloadWorker.requestControl(prefs,cur.jobId(),"cancel");
            SyncService.dirty=true;start();render();
        });
        dlCancel.setTextColor(Color.WHITE);dlCancel.setBackground(round(0xffdc2626,0,0,10));
        dlRetry=button(dlActions,"Thử lại lỗi",()->{
            var cur=DownloadWorker.live;
            if(cur==null)return;
            DownloadWorker.requestControl(prefs,cur.jobId(),"retry");
            SyncService.dirty=true;start();render();
        });
        dlRetry.setTextColor(Color.WHITE);dlRetry.setBackground(round(0xff16a34a,0,0,10));
        dlRetry.setVisibility(View.GONE);

        LinearLayout hardware=card(root),deviceRow=row(hardware);
        device=label(deviceRow,"",15);expand(device);icon(device,R.drawable.lv_phone);
        Button rename=small(deviceRow,"Đổi tên",this::rename);icon(rename,R.drawable.lv_edit);
        rename.setBackground(round(0xffedf6ff,0,0,22));
        divider(hardware);
        LinearLayout connectionRow=row(hardware);
        connectionRow.setPadding(0,dp(7),0,0);
        vault=label(connectionRow,"",16);
        vault.setGravity(Gravity.CENTER_VERTICAL);
        vault.setSingleLine(false);
        vault.setEllipsize(TextUtils.TruncateAt.END);
        expand(vault);
        icon(vault,R.drawable.lv_pc);
        LinearLayout routes=column();
        connectionRow.addView(routes,new LinearLayout.LayoutParams(dp(68),-2));
        usbBadge=routeBadge(routes,"USB");
        wifiBadge=routeBadge(routes,"Wi-Fi");
        transportSelect=new Button(this);
        transportSelect.setTextSize(14);
        transportSelect.setTextColor(ink);
        transportSelect.setElevation(0);transportSelect.setStateListAnimator(null);
        transportSelect.setAllCaps(false);
        LinearLayout.LayoutParams selLp=new LinearLayout.LayoutParams(dp(76),dp(42));
        selLp.leftMargin=dp(8);
        connectionRow.addView(transportSelect,selLp);
        transportSelect.setOnClickListener(v->chooseTransport());
        usbProgressButton=button(hardware,"Bật đồng bộ USB",()->{
            new AlertDialog.Builder(this).setTitle("Thiết lập USB lần đầu")
                .setMessage("Chọn Download/LocalVault để nhận yêu cầu từ máy tính. Nếu chưa có, hãy tạo thư mục LocalVault trong Download. Quyền này dùng để trao đổi yêu cầu, lựa chọn và tiến độ.")
                .setPositiveButton("Chọn thư mục",(dialog,which)->usbProgressSetup()).setNegativeButton("Đóng",null).show();
        });
        connectionNote=label(hardware,"",13);connectionNote.setTextColor(muted);
        LinearLayout folders=card(root),fl=row(folders);
        folderInfo=label(fl,"Thư mục sao lưu",14);expand(folderInfo);icon(folderInfo,R.drawable.lv_folder);
        preview=row(fl);title(fl,"  ›",21).setTextColor(muted);
        folders.setOnClickListener(v->go(2));
        LinearLayout settings=card(root);
        receiveToggle=new Switch(this);
        receiveToggle.setText("Cho phép nhận tệp từ PC này");
        icon(receiveToggle,R.drawable.lv_phone);
        receiveToggle.setThumbTintList(android.content.res.ColorStateList.valueOf(Color.WHITE));
        receiveToggle.setTrackDrawable(round(0xffe2e8f0,0,0,18));receiveToggle.setSwitchMinWidth(dp(43));
        receiveToggle.setTrackTintList(new android.content.res.ColorStateList(new int[][]{{android.R.attr.state_checked},{}},new int[]{0xff16a34a,0xffdce4ed}));
        receiveToggle.setTextSize(15);receiveToggle.setTextColor(ink);
        receiveToggle.setChecked(DownloadWorker.isReceiveAllowed(prefs));
        receiveToggle.setOnCheckedChangeListener((v,b)->{
            DownloadWorker.setReceiveAllowed(prefs,b);
            SyncService.dirty=true;start();
        });
        settings.addView(receiveToggle,-1,dp(49));divider(settings);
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
        LinearLayout head=row(pages[2]);
        TextView back=title(head,"Thư mục sao lưu",19);icon(back,R.drawable.lv_arrow);expand(back);back.setOnClickListener(v->go(0));
        all=small(head,"Chọn tất cả",this::selectAll);all.setBackgroundColor(Color.TRANSPARENT);
        LinearLayout overview=card(pages[2]),totalsRow=row(overview);
        summary=label(totalsRow,"",13);summary.setTextColor(blue);summary.setTextSize(14);summary.setTypeface(Typeface.DEFAULT_BOLD);
        summary.setPadding(dp(9),dp(5),dp(9),dp(5));summary.setBackground(round(0xffdfedfc,0,0,12));
        summary.setLayoutParams(new LinearLayout.LayoutParams(-2,-2));
        totalSize=title(totalsRow,"",14);totalSize.setGravity(Gravity.END);expand(totalSize);
        selection=new ProgressBar(this,null,android.R.attr.progressBarStyleHorizontal);
        selection.setProgressTintList(android.content.res.ColorStateList.valueOf(0xff91c5ee));
        overview.addView(selection,-1,dp(16));
        hint=label(overview,"ⓘ  Nhấn giữ thư mục để xem đường dẫn",13);hint.setTextColor(muted);
        albums=column();
        int folderCols=Math.max(2,(getResources().getConfiguration().screenWidthDp-24)/170);
        foldersRecycler=new RecyclerView(this);
        foldersRecycler.setPadding(0,dp(2),0,dp(12));
        foldersRecycler.setClipToPadding(false);
        foldersRecycler.setItemAnimator(null);
        foldersLayoutManager=new GridLayoutManager(this,folderCols);
        foldersLayoutManager.setSpanSizeLookup(new GridLayoutManager.SpanSizeLookup(){
            @Override public int getSpanSize(int position){
                return position>=folderRows.size()?folderCols:1;
            }
        });
        foldersRecycler.setLayoutManager(foldersLayoutManager);
        foldersAdapter=new FolderAdapter();
        foldersRecycler.setAdapter(foldersAdapter);
        pages[2].addView(foldersRecycler,new LinearLayout.LayoutParams(-1,0,1));
        pcInfo=new TextView(this);pcInfo.setTextSize(13);pcInfo.setTextColor(Color.rgb(25,51,84));
        pcInfo.setPadding(dp(14),dp(12),dp(14),dp(12));
        pcInfo.setBackground(round(Color.WHITE,0xffdfe5ec,1,13));
        icon(pcInfo,R.drawable.lv_pc);
        footer=row(shell);footer.setBackground(round(Color.WHITE,0xffdde5ed,1,16));footer.setElevation(dp(4));footer.setPadding(dp(15),0,dp(14),0);
        choice=label(footer,"",13);expand(choice);
        save=small(footer,"Lưu và sao lưu",this::saveFolders);save.setTextColor(Color.WHITE);save.setBackground(round(blue,0,0,24));save.setPadding(dp(23),0,dp(23),0);
        head=row(pages[3]);expand(title(head,"Lịch sử",22));date=small(head,"Lọc ngày",this::pickDate);icon(date,R.drawable.lv_calendar);
        Button clear=small(head,"Xóa",()->deleteLog(displayed));icon(clear,R.drawable.lv_delete);
        clear.setBackground(round(0xffffe9e8,0xffefb1ad,1,10));clear.setTextColor(0xffb52c28);
        ((LinearLayout.LayoutParams)clear.getLayoutParams()).leftMargin=dp(6);
        LinearLayout filterBar=row(pages[3]);
        for(int i=0;i<filters.length;i++){
            int k=i;
            filters[i]=button(filterBar,new String[]{"Tất cả","Hoàn tất","Tạm dừng","Lỗi"}[i],()->{filter=k;render();});
            filters[i].setTextSize(12);filters[i].setPadding(0,0,0,0);
        }
        LinearLayout totals=row(card(pages[3]));
        for(int j=0;j<3;j++){
            if(j>0){View sep=new View(this);sep.setBackgroundColor(0xffe3e8ef);totals.addView(sep,dp(1),dp(34));}
            LinearLayout col=column();totals.addView(col);expand(col);
            if(j==2)col.setOnClickListener(v->{filter=filter==3?0:3;render();});
            metrics[j]=title(col,"",19);metrics[j].setGravity(Gravity.CENTER);metrics[j].setPadding(0,0,0,0);
            TextView sub=label(col,new String[]{"Đã sao lưu","Dung lượng","Lỗi"}[j],13);
            sub.setGravity(Gravity.CENTER);sub.setPadding(0,0,0,0);sub.setTextColor(muted);
        }
        liveCard=card(pages[3]);liveCard.setBackground(round(Color.WHITE,0xffacd3f5,1,13));
        live=label(liveCard,"",14);icon(live,R.drawable.lv_cloud);
        liveMeter=new Stripes();
        liveCard.addView(liveMeter,-1,dp(8));
        events=column();pages[3].addView(events);
        divider(shell);LinearLayout bottom=row(shell);bottom.setBackgroundColor(Color.WHITE);
        String[] navTitles={"Sao lưu","Lưu trữ","Thư mục","Lịch sử"};
        int[] navIcons={R.drawable.lv_cloud,R.drawable.lv_library,R.drawable.lv_folder,R.drawable.lv_past};
        for(int i=0;i<4;i++){
            int k=i;nav[i]=button(bottom,navTitles[i],()->go(k));
            nav[i].setCompoundDrawablesWithIntrinsicBounds(0,navIcons[i],0,0);
            nav[i].setPadding(0,dp(5),0,dp(5));
            nav[i].setTextSize(12);
            nav[i].setMinHeight(dp(62));nav[i].setMinimumHeight(dp(62));
        }
        setContentView(shell);go(0);
    }
    void showDevice(){
        lines(device,identity.name(),"Mã thiết bị: "+identity.code());
    }
    void renderDownloadCard(){
        boolean allowedNow=DownloadWorker.isReceiveAllowed(prefs);
        if(receiveToggle!=null && receiveToggle.isChecked()!=allowedNow){
            receiveToggle.setChecked(allowedNow);
        }
        var dl=DownloadWorker.live;
        if(dl==null){
            downloadCard.setVisibility(View.GONE);
            return;
        }
        downloadCard.setVisibility(View.VISIBLE);
        boolean isPaused="paused".equals(dl.status());
        boolean isRunning="running".equals(dl.status())||"queued".equals(dl.status());
        boolean awaitingPerm="awaiting_permission".equals(dl.status());
        int pct=dl.totalBytes()>0
            ?(int)Math.min(100,Math.max(0,100L*dl.receivedBytes()/dl.totalBytes()))
            :(dl.total()>0?(int)Math.min(100,100L*dl.done()/dl.total()):0);
        dlStripes.setProgress(pct);
        dlStripes.setAnimated(isRunning);
        dlStripes.setVisibility(isRunning||isPaused?View.VISIBLE:View.GONE);

        String st;
        if(awaitingPerm){
            st="Bật \"Cho phép nhận tệp từ PC này\" bên dưới để tự động nhận tệp.";
        }else if(isPaused){
            st="Đã tạm dừng tải về điện thoại";
        }else if(isRunning){
            st=dl.currentName()!=null&&!dl.currentName().isEmpty()
                ?"Đang tải: "+dl.currentName()
                :"Đang tải về điện thoại…";
        }else if("completed_with_errors".equals(dl.status())){
            st="Hoàn tất với "+dl.failed()+" lỗi"+(dl.lastError()!=null&&!dl.lastError().isEmpty()?" · "+dl.lastError():"");
        }else{
            st="Trạng thái: "+dl.status();
        }
        dlStatus.setText(st);
        String spd=isRunning&&dl.speed()>1024?String.format(Locale.getDefault()," · %.1f MB/s",dl.speed()/1048576d):"";
        dlStats.setText(String.format(Locale.forLanguageTag("vi-VN"),
            "%,d / %,d mục · %s / %s%s",
            dl.done(),dl.total(),size(dl.receivedBytes()),size(dl.totalBytes()),spd));

        dlToggle.setVisibility(isRunning||isPaused?View.VISIBLE:View.GONE);
        String dlToggleKey=isPaused?"resume":"pause";
        if(!dlToggleKey.equals(dlToggle.getTag())){
            dlToggle.setTag(dlToggleKey);
            dlToggle.setText(isPaused?"Tiếp tục":"Tạm dừng");
            dlToggle.setTextColor(Color.WHITE);
            dlToggle.setBackground(round(isPaused?0xff2563eb:0xffda7906,0,0,10));
        }
        dlCancel.setVisibility(isRunning||isPaused||awaitingPerm?View.VISIBLE:View.GONE);
        dlRetry.setVisibility(dl.failed()>0&&!isRunning?View.VISIBLE:View.GONE);
        dlActions.setVisibility(dlToggle.getVisibility()==View.VISIBLE||dlCancel.getVisibility()==View.VISIBLE||dlRetry.getVisibility()==View.VISIBLE?View.VISIBLE:View.GONE);
    }
    protected void onStart(){
        super.onStart();showDevice();SyncService.visible=true;SyncService.dirty=true;start();update.run();
    }
    protected void onStop(){SyncService.visible=false;handler.removeCallbacks(update);super.onStop();}
    @Override protected void onDestroy(){
        if(usbDialog!=null&&usbDialog.isShowing())usbDialog.dismiss();
        usbDialog=null;
        if(libraryTab!=null)libraryTab.destroy();
        super.onDestroy();
    }
    private String lastConfigRaw="",lastPauseStyleKey="",lastTransportKey="";
    private JSONObject cachedConfigJson=new JSONObject();
    private JSONObject parsedConfig(String raw){
        if(raw.equals(lastConfigRaw))return cachedConfigJson;
        lastConfigRaw=raw;
        try{cachedConfigJson=new JSONObject(raw);}catch(JSONException ignored){cachedConfigJson=new JSONObject();}
        return cachedConfigJson;
    }
    void render(){
        showRequest();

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
        boolean usb=!UsbChannel.session.isEmpty();
        scanButton.setEnabled(!SyncService.pairing&&!prefs.contains("invite"));
        boolean usbLive=usb && UsbProgress.recent();
        usbProgressButton.setVisibility(prefs.contains("usbTree")?View.GONE:View.VISIBLE);
        usbProgressButton.setText("Thiết lập USB · Cấp quyền thư mục");
        var transfer=usbLive?UsbProgress.current:SyncService.transfer;
        boolean active=transfer!=null&&(usbLive||SyncService.status.startsWith("Đang sao lưu"));
        boolean online=SyncService.contact>0&&SystemClock.elapsedRealtime()-SyncService.contact<12000;
        boolean wifiAvailable=online&&prefs.contains("token");
        routeState(usbBadge,"USB",R.drawable.lv_usb,usb);
        routeState(wifiBadge,"Wi-Fi",R.drawable.lv_wifi,wifiAvailable);
        String selected=prefs.getString("transport",usb?"USB":"Wi-Fi");
        if(selected.equals("USB")&&!usb&&wifiAvailable)selected="Wi-Fi";
        if(selected.equals("Wi-Fi")&&!wifiAvailable&&usb)selected="USB";
        if(usb||wifiAvailable){
            transportSelect.setVisibility(View.VISIBLE);
            if(!selected.equals(lastTransportKey)){
                lastTransportKey=selected;
                transportSelect.setText(selected+" ▾");
                transportSelect.setBackground(round(0xfff4f7fb,0xffd5dce5,1,12));
            }
        }else transportSelect.setVisibility(View.GONE);
        boolean hasWifi=prefs.contains("token"), hasUsb=prefs.contains("usbTrusted"), hasData=hasWifi||hasUsb;
        String usbPc=prefs.getString("usbPc",""), wifiPc=prefs.getString("vault","");
        boolean hasUsbRevision=false;
        try{hasUsbRevision=new JSONObject(prefs.getString("usbConfig","{}")).has("revision");}catch(JSONException ignored){}
        String connectingTarget=!UsbChannel.connectingPc.isEmpty()?UsbChannel.connectingPc:
            (usb && UsbChannel.connectingSince>0 && SystemClock.elapsedRealtime()-UsbChannel.connectingSince<2200 && !hasUsbRevision?usbPc:"");
        boolean usbConnecting=!connectingTarget.isEmpty();
        if(usbConnecting){
            String connectingSub=UsbChannel.pending!=null?"USB · Chờ xác nhận kết nối":
                "restore".equals(UsbChannel.lastKind)?"USB · Đang khôi phục phiên làm việc":"USB · Đang thiết lập kết nối";
            lines(vault,"Đang kết nối tới "+connectingTarget+"…",connectingSub);
        }else if(usb){
            String pcName=usbPc.isEmpty()?"PC":usbPc;
            if(SyncService.allowed(this)){
                if(!("plain:"+pcName).equals(vault.getTag())){
                    vault.setTag("plain:"+pcName);
                    vault.setTextColor(ink);vault.setTextSize(16);vault.setTypeface(Typeface.DEFAULT_BOLD);
                    vault.setText(pcName);
                }
            }else lines(vault,pcName,"Cấp quyền đọc ảnh và video");
        }else if(online){
            String pcName=wifiPc.isEmpty()?"Máy tính":wifiPc;
            if(!("plain:"+pcName).equals(vault.getTag())){
                vault.setTag("plain:"+pcName);
                vault.setTextColor(ink);vault.setTextSize(16);vault.setTypeface(Typeface.DEFAULT_BOLD);
                vault.setText(pcName);
            }
        }else if(SyncService.pairing || prefs.contains("invite")){
            lines(vault,"Đang kết nối tới máy tính…","Wi-Fi · Đang xác thực mã QR");
        }else if(!hasData){
            lines(vault,"Chưa có kết nối","Hãy kết nối bằng USB hoặc Wi-Fi");
        }else if(hasUsb && !hasWifi){
            lines(vault,usbPc.isEmpty()?"Máy tính":usbPc,"Chọn Truyền tệp");
        }else{
            lines(vault,wifiPc.isEmpty()?"Máy tính":wifiPc,hasUsb?"Chờ USB hoặc Wi-Fi":"Chờ kết nối Wi-Fi");
        }
        boolean connected=usb||online;
        boolean showOfflineBanner=!connected&&!usbConnecting&&!SyncService.pairing&&!prefs.contains("invite");
        offlineBanner.setVisibility(showOfflineBanner?View.VISIBLE:View.GONE);
        if(showOfflineBanner){
            String offMsg=hasData
                ?"Mở LocalVault trên PC cùng Wi-Fi hoặc cắm cáp USB"
                :"Quét mã QR hoặc cắm cáp USB để ghép nối với PC";
            if(!offMsg.contentEquals(offlineSubtitle.getText()))offlineSubtitle.setText(offMsg);
            offlineRetryBtn.setVisibility(hasData?View.VISIBLE:View.GONE);
        }
        String speedText=active?String.format(Locale.getDefault(),"%.1f MB/s",transfer.speed()/1048576d):"";
        boolean waitingCable=usb || !online&&prefs.contains("usbTrusted");
        String display=usbLive?UsbProgress.message:waitingCable?UsbChannel.status:SyncService.status;
        int left=active?Math.max(0,transfer.remaining()):0;
        String subtitle=active&&transfer.count()>0
            ? String.format(Locale.forLanguageTag("vi-VN"),"Đang sao lưu · Còn %,d mục",left)
            : display;
        if(!subtitle.contentEquals(status.getText()))status.setText(subtitle);
        status.setContentDescription(active?subtitle+" · "+speedText:subtitle);
        String state=SyncService.status;
        boolean note=!active&&(state.startsWith("Kiểm tra")||state.startsWith("Thiếu")||state.startsWith("Chờ cắm")||state.startsWith("Đang đối")||SyncService.backgroundBlocked);
        connectionNote.setVisibility(note?View.VISIBLE:View.GONE);
        if(note){
            CharSequence noteText=SyncService.backgroundBlocked
                ?"Android đang chặn chạy nền. Mở Cài đặt pin không hạn chế bên dưới."
                :status.getText();
            if(!noteText.equals(connectionNote.getText()))connectionNote.setText(noteText);
        }
        String raw=configText();
        JSONObject cfgObj=parsedConfig(raw);
        if(cableConfig()){
            halted=cfgObj.optBoolean("paused");
        }else{
            String editPause=prefs.getString("edit:pause",null);
            if(editPause!=null){
                try{halted=new JSONObject(editPause).optBoolean("paused");}catch(JSONException ignored){halted=cfgObj.optBoolean("paused");}
            }else halted=cfgObj.optBoolean("paused");
        }
        if(usbLive && UsbProgress.message.startsWith("Đã tạm dừng"))halted=true;
        if(halted){active=false;if(!"Đã tạm dừng sao lưu".contentEquals(status.getText()))status.setText("Đã tạm dừng sao lưu");}
        boolean wifiCancel=!cableConfig()&&prefs.getString("edit:pause","").contains("cancelResume");
        boolean wifiWaiting=!cableConfig()&&prefs.contains("edit:pause");
        boolean waiting=wifiWaiting||cableConfig()&&prefs.contains("usbPending");
        boolean cancelling=wifiCancel||waiting&&!wifiWaiting&&prefs.getString("usbPending","").contains("cancelSequence");
        boolean pausing=wifiWaiting&&!pendingWifiResume()&&!wifiCancel;
        if(waiting && cableConfig() && !cancelling)try{
            var command=new JSONObject(prefs.getString("usbPending","{}"));
            pausing=command.optBoolean("paused") && !cfgObj.optBoolean("paused");
        }catch(JSONException ignored){}
        if(waiting){
            active=false;
            String waitMsg=!connected?"Chờ kết nối lại với PC":cancelling?"Đang chờ PC xác nhận hủy…":
                pausing?"Đang chờ PC xác nhận tạm dừng…":"Đang chờ PC xác nhận…";
            if(!waitMsg.contentEquals(status.getText()))status.setText(waitMsg);
        }
        status.setTextColor(active?0xff078560:0xff52647b);
        status.setContentDescription(status.getText());
        spinner.setVisibility(waiting?View.VISIBLE:View.GONE);
        ring.setVisibility(waiting?View.GONE:View.VISIBLE);
        meter.setVisibility(active?View.VISIBLE:View.GONE);
        progressLine.setVisibility(active?View.VISIBLE:View.GONE);
        if(active){
            meter.setIndeterminate(transfer.count()==0);
            meter.setProgress(transfer.percent(),true);
            percent.setText(transfer.count()==0?"":transfer.percent()+"%");
            phase.setText(transfer.count()==0?"Đang chuẩn bị tệp…":speedText);
        }
        ring.running(active);
        boolean canControl=cableConfig()&&prefs.contains("usbTrusted")&&prefs.contains("usbTree");
        backupControls.setVisibility(!waiting&&(waitingCable || usbLive&&!online)&&!canControl ? View.GONE:View.VISIBLE);
        // Refresh the button even when only progress changed and the folder list is cached.
        String mode=cfgObj.optString("backupState");
        boolean complete="Complete".equals(mode)||"Unchanged".equals(mode);
        boolean canPause=active || "Running".equals(mode) && usbLive && UsbProgress.current!=null;
        boolean idle=!waiting && ("NoFolders".equals(mode) || !halted && !canPause);
        String caption=switch(mode){
            case "NoFolders" -> "Chưa chọn thư mục";
            case "Empty" -> "Thư mục trống";
            case "Complete" -> "Đã sao lưu xong";
            case "Unchanged" -> "Không có sự thay đổi";
            case "Review" -> "Cần đối chiếu lại";
            default -> online||usb?"Chờ sao lưu":"Chờ kết nối";
        };
        if(idle && connected && (complete || "Empty".equals(mode) || "NoFolders".equals(mode) || "Review".equals(mode))){
            String idleMsg="Complete".equals(mode)?"Đã sao lưu hoàn thành":usb?"USB đã kết nối":"Wi-Fi đã kết nối";
            if(!idleMsg.contentEquals(status.getText())){status.setText(idleMsg);status.setContentDescription(idleMsg);}
        }
        String pauseLabel=idle?caption:waiting?(cancelling?"Đang hủy…":pausing?"Đang tạm dừng…":"Hủy"):halted?"Tiếp tục":"Tạm dừng";
        String pauseKey=idle+"|"+complete+"|"+waiting+"|"+cancelling+"|"+pausing+"|"+halted+"|"+pauseLabel;
        if(!pauseKey.equals(lastPauseStyleKey)){
            lastPauseStyleKey=pauseKey;
            pause.setGravity(Gravity.CENTER);
            pause.setEnabled(!idle&&!cancelling&&!pausing);
            pause.setTextColor(idle?(complete?0xff087852:0xff52647b):Color.WHITE);
            pause.setBackground(round(idle?(complete?0xffd8f6e9:0xffe8edf4):
                waiting?0xffdc2626:halted?0xff2563eb:0xffda7906,0,0,10));
            pause.setText(pauseLabel);
            if(idle||pausing)pause.setCompoundDrawablesRelative(null,null,null,null);
            else{
                icon(pause,waiting?android.R.drawable.ic_menu_close_clear_cancel:halted?R.drawable.lv_cloud:R.drawable.lv_pause);
                pause.setCompoundDrawableTintList(android.content.res.ColorStateList.valueOf(Color.WHITE));
            }
        }
        backup.setVisibility(!usbConnecting && (online || waiting || waitingCable || usbLive || (active&&online)||(halted&&prefs.contains("token")))?View.VISIBLE:View.GONE);
        renderDownloadCard();
        Bitmap cover=active&&SyncService.allowed(this)?FolderCovers.image(transfer.album()):null;
        more.setText(String.format(Locale.forLanguageTag("vi-VN"),"+%,d",left));
        backupPreview.setVisibility(cover==null?View.GONE:View.VISIBLE);
        if(thumb.getTag()!=cover){thumb.setImageBitmap(cover);thumb.setTag(cover);}
        liveCard.setVisibility(active&&(online||usbLive)&&filter==0&&(day.isEmpty()||day.equals(fmt(transfer.start(),"dd/MM/yyyy")))?View.VISIBLE:View.GONE);
        if(active){
            lines(live,(usbLive?"Đang sao lưu qua USB":"Đang đồng bộ lên "+prefs.getString("vault","PC"))+"  ·  Còn "+transfer.remaining()+" mục",
                "Bắt đầu "+fmt(transfer.start(),"HH:mm")+"  ·  "+speedText);
            liveMeter.setProgress(transfer.percent());
        }
        if(tab==1 && libraryTab!=null)libraryTab.onTick();
        if(tab==3)logPage();
        boolean hasPerm=SyncService.allowed(this);
        grant.setVisibility(hasPerm?View.GONE:View.VISIBLE);
        if(!hasPerm && Build.VERSION.SDK_INT>=34 && checkSelfPermission("android.permission.READ_MEDIA_VISUAL_USER_SELECTED")==PackageManager.PERMISSION_GRANTED){
            grant.setText("Đang chỉ cấp quyền một số ảnh · Chọn 'Cho phép tất cả'");
        }else if(!hasPerm){
            grant.setText("Cấp quyền ảnh, video và vị trí gốc");
        }
        if(!showing&&(usb||prefs.contains("token"))&&!SyncService.allowed(this)&&!prefs.getBoolean("asked",false)){
            prefs.edit().putBoolean("asked",true).apply();permissions();
        }
        String usbPendingStr=prefs.getString("usbPending","");
        String usbErrorStr=prefs.getString("usbError","");
        int coverVer=FolderCovers.version();
        boolean dataChanged=!raw.equals(lastFoldersRaw)||!usbPendingStr.equals(lastUsbPending)
            ||!usbErrorStr.equals(lastUsbError)||hasPerm!=lastHasPerm||editSeq!=lastEditSeq;
        if(dataChanged){
            lastFoldersRaw=raw;lastUsbPending=usbPendingStr;lastUsbError=usbErrorStr;
            lastHasPerm=hasPerm;lastEditSeq=editSeq;lastCoverVer=coverVer;
            try{
                JSONObject config=cfgObj;
                boolean paused=cableConfig()?config.optBoolean("paused"):new JSONObject(prefs.getString("edit:pause",raw)).optBoolean("paused");
                halted=paused;
                ring.invalidate();
                String remainingText=paused&&!waiting?pausedRemaining(config):"";
                remainingLabel.setText(remainingText);
                remainingLabel.setVisibility(remainingText.isEmpty()?View.GONE:View.VISIBLE);
                JSONArray rows=config.optJSONArray("albums");
                if(!profile.equals(config.optString("id"))){draft.clear();profile=config.optString("id");}
                rebuildFolderData(rows,config.optJSONObject("remaining"));
            }catch(JSONException ignored){}
        }else if(coverVer!=lastCoverVer){
            lastCoverVer=coverVer;
            refreshFolderPreviewThumbs();
            if(tab==2 && foldersAdapter!=null && foldersLayoutManager!=null && !folderRows.isEmpty()){
                int f=Math.max(0,foldersLayoutManager.findFirstVisibleItemPosition());
                int l=Math.min(folderRows.size()-1,foldersLayoutManager.findLastVisibleItemPosition());
                if(l>=f)foldersAdapter.notifyItemRangeChanged(f,l-f+1,"cover");
            }
        }
    }

    GradientDrawable round(int fill,int edge,int stroke,int radius){
        GradientDrawable shape=new GradientDrawable();
        shape.setColor(fill);shape.setCornerRadius(dp(radius));
        if(stroke>0)shape.setStroke(dp(stroke),edge);
        return shape;
    }
    boolean pending(JSONObject a)throws JSONException{
        if(cableConfig()){
            JSONObject changes=new JSONObject(prefs.getString("usbPending","{}")).optJSONObject("selections");
            return changes==null?a.optBoolean("selected"):changes.optBoolean(a.getString("id"),a.optBoolean("selected"));
        }
        String editRaw=prefs.getString("edit:"+a.getString("id"),null);
        if(editRaw==null)return a.optBoolean("selected");
        return new JSONObject(editRaw).getBoolean("selected");
    }
    void selectAll(){
        boolean on=all.getText().equals("Chọn tất cả");
        draft.clear();
        for(FolderRow r:folderRows){
            if(r.current!=on)draft.put(r.id,on);
        }
        updateFolderSummary();
        if(foldersAdapter!=null)foldersAdapter.notifyItemRangeChanged(0,folderRows.size());
    }
    void saveFolders(){
        try{
            JSONObject config=parsedConfig(configText());
            if(!profile.equals(config.optString("id")))return;
            if(cableConfig()){
                if(!sendCable(config,draft,config.optBoolean("paused")))return;
            }else{
                SharedPreferences.Editor edit=prefs.edit();
                for(var e:draft.entrySet())edit.putString("edit:"+e.getKey(),new JSONObject()
                    .put("revision",config.getInt("revision")).put("album",e.getKey()).put("selected",e.getValue()).toString());
                edit.apply();
                editSeq++;
                start();
            }
            go(0);
            scrolls[0].scrollTo(0,0);
        }catch(JSONException ignored){}
    }
    TextView caption(LinearLayout tile,String text,int size){
        TextView t=label(tile,text,size);
        t.setPadding(0,dp(2),0,0);t.setSingleLine(true);t.setEllipsize(TextUtils.TruncateAt.END);
        return t;
    }
    void rebuildFolderData(JSONArray rows,JSONObject counts)throws JSONException{
        folderRows.clear();
        int count=rows==null?0:rows.length();
        all.setVisibility(count==0?View.GONE:View.VISIBLE);
        save.setVisibility(count==0?View.GONE:View.VISIBLE);
        if(cableConfig())pcInfo.setText(prefs.contains("usbPending")?"Đang chờ PC xác nhận…":prefs.getString("usbError",prefs.contains("usbTrusted")?"USB · Dùng chung lựa chọn với PC":"Mở trang chính để thiết lập USB."));
        else pcInfo.setText("PC đã ghép có thể xem ảnh thu nhỏ khi mở quản lý.\n"+prefs.getString("vault","Chưa ghép nối"));
        if(count==0){
            totalSize.setText("");selection.setProgress(0);choice.setText("");
            folderInfo.setText("Thư mục sao lưu");preview.removeAllViews();
            summary.setText("Chưa có thư mục được cấp quyền.");
            if(foldersAdapter!=null)foldersAdapter.notifyDataSetChanged();
            return;
        }
        boolean isCable=cableConfig();
        JSONObject usbChanges=isCable?new JSONObject(prefs.getString("usbPending","{}")).optJSONObject("selections"):null;
        for(int i=0;i<count;i++){
            JSONObject a=rows.getJSONObject(i);
            String id=a.getString("id"),path=a.getString("name");
            boolean current;
            if(isCable){
                current=usbChanges==null?a.optBoolean("selected"):usbChanges.optBoolean(id,a.optBoolean("selected"));
            }else{
                String er=prefs.getString("edit:"+id,null);
                current=er==null?a.optBoolean("selected"):new JSONObject(er).optBoolean("selected",a.optBoolean("selected"));
            }
            long b=a.getLong("bytes");
            int tc=a.getInt("count");
            int slash=path.lastIndexOf('/');
            String name=slash>=0&&slash<path.length()-1?path.substring(slash+1):new java.io.File(path).getName();
            if(name.isEmpty())name="Thư mục gốc";
            JSONObject stats=counts==null?null:counts.optJSONObject(id);
            int remaining=stats==null?tc:stats.optInt("count");
            boolean estimated=stats==null||stats.optBoolean("estimated");
            boolean complete=remaining==0&&(!estimated||isCable&&stats!=null&&!stats.optBoolean("mismatch"));
            String countRight=(estimated?"≈ ":"")+String.format("%,d",remaining);
            String progress=complete?"Đã sao lưu toàn bộ":"Còn "+countRight+" mục";
            String detail=id+"\n"+progress+" · Tổng "+tc+" mục · "+size(b);
            folderRows.add(new FolderRow(id,path,name,b,tc,current,complete,progress,countRight,detail));
        }
        updateFolderSummary();
        refreshFolderPreviewThumbs();
        if(foldersAdapter!=null)foldersAdapter.notifyDataSetChanged();
    }
    void updateFolderSummary(){
        int count=folderRows.size(),selected=0,savedCount=0;
        long bytes=0,savedBytes=0;
        for(FolderRow r:folderRows){
            boolean on=draft.getOrDefault(r.id,r.current);
            if(on){selected++;bytes+=r.bytes;}
            if(r.current){savedCount++;savedBytes+=r.bytes;}
        }
        all.setText(selected==count?"Bỏ chọn tất cả":"Chọn tất cả");
        save.setEnabled(!draft.isEmpty());save.setAlpha(draft.isEmpty()?0.55f:1);
        summary.setText("Đã chọn "+selected+"/"+count+" thư mục");
        totalSize.setText(size(bytes));selection.setMax(Math.max(1,count));selection.setProgress(selected);
        lines(choice,"Đã chọn "+selected+" thư mục","Tổng "+size(bytes));
        lines(folderInfo,"Thư mục sao lưu","Đã chọn "+savedCount+"/"+count+"  ·  "+size(savedBytes));
    }
    void refreshFolderPreviewThumbs(){
        preview.removeAllViews();
        if(!SyncService.allowed(this))return;
        for(FolderRow r:folderRows){
            if(!r.current)continue;
            Bitmap bitmap=FolderCovers.image(r.id);
            if(bitmap!=null){
                ImageView mini=new ImageView(this);mini.setImageBitmap(bitmap);
                mini.setBackground(round(Color.WHITE,0,0,6));mini.setClipToOutline(true);
                preview.addView(mini,dp(24),dp(24));
                if(preview.getChildCount()>=3)break;
            }
        }
    }
    final class FolderVH extends RecyclerView.ViewHolder {
        final LinearLayout tile,countRow;
        final FrameLayout photo;
        final ImageView img;
        final TextView mark,nameView,countRight,completeLabel,selectedBadge;
        FolderVH(LinearLayout tile,FrameLayout photo,ImageView img,TextView mark,TextView nameView,
                 LinearLayout countRow,TextView countRight,TextView completeLabel,TextView selectedBadge){
            super(tile);
            this.tile=tile;this.photo=photo;this.img=img;this.mark=mark;this.nameView=nameView;
            this.countRow=countRow;this.countRight=countRight;this.completeLabel=completeLabel;this.selectedBadge=selectedBadge;
        }
    }
    final class FolderAdapter extends RecyclerView.Adapter<RecyclerView.ViewHolder> {
        private final int tileBlue=Color.rgb(0,101,195);
        @Override public int getItemViewType(int pos){return pos>=folderRows.size()?1:0;}
        @Override public int getItemCount(){return folderRows.size()+1;}
        @Override public RecyclerView.ViewHolder onCreateViewHolder(ViewGroup parent,int viewType){
            if(viewType==1){
                FrameLayout wrap=new FrameLayout(MainActivity.this);
                RecyclerView.LayoutParams lp=new RecyclerView.LayoutParams(-1,-2);
                lp.setMargins(dp(2),dp(8),dp(2),dp(8));
                wrap.setLayoutParams(lp);
                if(pcInfo.getParent() instanceof ViewGroup old)old.removeView(pcInfo);
                wrap.addView(pcInfo,new FrameLayout.LayoutParams(-1,-2));
                return new RecyclerView.ViewHolder(wrap){};
            }
            LinearLayout tile=column();
            RecyclerView.LayoutParams layout=new RecyclerView.LayoutParams(-1,-2);
            layout.setMargins(dp(5),dp(6),dp(5),dp(6));
            tile.setLayoutParams(layout);
            tile.setPadding(dp(10),dp(10),dp(10),dp(10));
            FrameLayout photo=new FrameLayout(MainActivity.this);
            tile.addView(photo,new LinearLayout.LayoutParams(-1,dp(110)));
            photo.setBackground(round(0xffe4ebf3,0,0,9));photo.setClipToOutline(true);
            ImageView img=new ImageView(MainActivity.this);
            photo.addView(img,new FrameLayout.LayoutParams(-1,-1));
            TextView mark=new TextView(MainActivity.this);
            mark.setGravity(Gravity.CENTER);mark.setTextColor(Color.WHITE);
            FrameLayout.LayoutParams pos=new FrameLayout.LayoutParams(dp(23),dp(23),Gravity.TOP|Gravity.END);
            pos.setMargins(0,dp(4),dp(4),0);photo.addView(mark,pos);
            TextView nameView=caption(tile,"",15);nameView.setTypeface(Typeface.DEFAULT_BOLD);
            LinearLayout countRow=row(tile);
            TextView left=caption(countRow,"Còn",13);left.setTextColor(muted);expand(left);
            TextView countRight=caption(countRow,"",13);countRight.setTextColor(muted);
            TextView completeLabel=caption(tile,"",12);completeLabel.setTextColor(0xff107653);
            TextView selectedBadge=caption(tile,"✓  Đã chọn",11);
            selectedBadge.setBackground(round(tileBlue,0,0,12));selectedBadge.setTextColor(Color.WHITE);
            selectedBadge.setPadding(dp(8),dp(2),dp(8),dp(2));
            selectedBadge.setLayoutParams(new LinearLayout.LayoutParams(-2,-2));
            return new FolderVH(tile,photo,img,mark,nameView,countRow,countRight,completeLabel,selectedBadge);
        }
        @Override public void onBindViewHolder(RecyclerView.ViewHolder holder,int position,List<Object> payloads){
            if(holder instanceof FolderVH vh && !payloads.isEmpty() && payloads.contains("cover") && position<folderRows.size()){
                bindCover(vh,folderRows.get(position));
                return;
            }
            onBindViewHolder(holder,position);
        }
        @Override public void onBindViewHolder(RecyclerView.ViewHolder holder,int position){
            if(!(holder instanceof FolderVH vh)||position>=folderRows.size())return;
            FolderRow r=folderRows.get(position);
            boolean on=draft.getOrDefault(r.id,r.current);
            vh.tile.setBackground(round(Color.WHITE,on?tileBlue:0xffdfe6ee,on?2:1,13));
            vh.mark.setText(on?"✓":"");
            vh.mark.setBackground(round(on?tileBlue:0xeaffffff,on?Color.WHITE:0xff64809c,2,14));
            vh.nameView.setText(r.name);
            if(!r.complete){
                vh.countRow.setVisibility(View.VISIBLE);
                vh.countRight.setText(r.countRight);
                vh.completeLabel.setVisibility(View.GONE);
                vh.selectedBadge.setVisibility(View.GONE);
                vh.photo.setForeground(null);
            }else{
                vh.countRow.setVisibility(View.GONE);
                vh.completeLabel.setVisibility(View.VISIBLE);
                vh.completeLabel.setText(r.progress);
                if(on){
                    vh.photo.setForeground(round(Color.TRANSPARENT,0xff21b96a,2,9));
                    vh.selectedBadge.setVisibility(View.VISIBLE);
                }else{
                    vh.photo.setForeground(null);
                    vh.selectedBadge.setVisibility(View.GONE);
                }
            }
            bindCover(vh,r);
            vh.tile.setTooltipText(r.detail);
            vh.tile.setContentDescription(r.path+", "+r.progress+", "+(on?"đã chọn":"chưa chọn"));
            vh.tile.setOnClickListener(v->{
                boolean curOn=draft.getOrDefault(r.id,r.current);
                if(r.current==curOn)draft.put(r.id,!curOn);else draft.remove(r.id);
                updateFolderSummary();
                int idx=vh.getBindingAdapterPosition();
                if(idx>=0)notifyItemChanged(idx);
            });
        }
        private void bindCover(FolderVH vh,FolderRow r){
            Bitmap bitmap=SyncService.allowed(MainActivity.this)?FolderCovers.image(r.id):null;
            if(bitmap!=null){vh.img.setImageBitmap(bitmap);vh.img.setScaleType(ImageView.ScaleType.CENTER_CROP);}
            else{vh.img.setImageResource(android.R.drawable.ic_menu_gallery);vh.img.setScaleType(ImageView.ScaleType.CENTER);}
        }
    }
}
