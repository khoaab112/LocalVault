package vault.sync;

import android.app.*;
import android.content.*;
import android.graphics.*;
import android.os.*;
import android.view.*;
import android.widget.*;
import com.google.zxing.BarcodeFormat;
import com.journeyapps.barcodescanner.*;
import java.util.Collections;

public class ScannerActivity extends Activity {
    BarcodeView camera;
    boolean finished,resumed,editing;
    int dp(int n){return Math.round(n*getResources().getDisplayMetrics().density);}
    TextView text(String label,int size){
        TextView v=new TextView(this);v.setText(label);v.setTextSize(size);v.setTextColor(Color.WHITE);
        v.setGravity(Gravity.CENTER);return v;
    }
    void accept(String value){
        if(finished)return;
        finished=true;setResult(RESULT_OK,new Intent().putExtra("qr",value));finish();
    }
    protected void onCreate(Bundle state){
        super.onCreate(state);
        LinearLayout root=new LinearLayout(this);root.setOrientation(LinearLayout.VERTICAL);root.setBackgroundColor(0xff202936);
        root.setOnApplyWindowInsetsListener((v,i)->{
            if(Build.VERSION.SDK_INT>=30){
                Insets b=i.getInsets(WindowInsets.Type.systemBars()|WindowInsets.Type.displayCutout());
                v.setPadding(b.left,b.top,b.right,b.bottom);
            }else{
                v.setPadding(i.getSystemWindowInsetLeft(),i.getSystemWindowInsetTop(),i.getSystemWindowInsetRight(),i.getSystemWindowInsetBottom());
            }
            return i;
        });
        LinearLayout head=new LinearLayout(this);root.addView(head,-1,dp(60));
        TextView back=text("←",26);back.setOnClickListener(v->finish());head.addView(back,dp(54),-1);
        TextView title=text("Quét mã QR",19);title.setTypeface(Typeface.DEFAULT_BOLD);head.addView(title,new LinearLayout.LayoutParams(0,-1,1));
        TextView help=text("ⓘ",24);help.setOnClickListener(v->new AlertDialog.Builder(this).setTitle("Ghép nối")
            .setMessage("Trên PC, mở Đồng bộ điện thoại → Thêm thiết bị. Đưa mã QR vào giữa khung hoặc chọn Sao chép mã trên PC rồi dán vào mục Nhập mã thủ công.")
            .setPositiveButton("Đóng",null).show());head.addView(help,dp(46),-1);
        FrameLayout view=new FrameLayout(this);root.addView(view,new LinearLayout.LayoutParams(-1,0,1));
        camera=new BarcodeView(this);camera.setDecoderFactory(new DefaultDecoderFactory(Collections.singleton(BarcodeFormat.QR_CODE)));
        camera.setMarginFraction(.08);view.addView(camera,-1,-1);
        View overlay=new View(this){
            final Paint paint=new Paint(Paint.ANTI_ALIAS_FLAG);
            final RectF rect=new RectF();
            final Path corner=new Path();
            float cachedW=-1,cachedH=-1;
            protected void onDraw(Canvas c){
                float w=getWidth(),h=getHeight(),side=Math.min(w*.60f,h*.60f),x=(w-side)/2,y=(h-side)/2;
                if(w!=cachedW||h!=cachedH){
                    cachedW=w;cachedH=h;
                    rect.set(x,y,x+side,y+side);
                    corner.reset();
                    corner.moveTo(x,y+side*.15f);
                    corner.lineTo(x,y+dp(11));
                    corner.quadTo(x,y,x+dp(11),y);
                    corner.lineTo(x+side*.15f,y);
                }
                c.save();c.clipOutRect(rect);c.drawColor(0x88000000);c.restore();
                paint.setStyle(Paint.Style.STROKE);paint.setStrokeWidth(dp(4));paint.setColor(0xff36baff);
                for(int i=0;i<4;i++){
                    c.save();c.rotate(90*i,w/2,h/2);
                    c.drawPath(corner,paint);c.restore();
                }
                float scan=y+side*(.5f+.47f*(float)Math.sin(SystemClock.uptimeMillis()*.003));
                paint.setColor(0x5503eeff);paint.setStrokeWidth(dp(6));
                c.drawLine(x,scan,x+side,scan,paint);
                paint.setColor(0xff21edff);paint.setStrokeWidth(dp(2));
                c.drawLine(x,scan,x+side,scan,paint);
                paint.setStyle(Paint.Style.FILL);paint.setTextAlign(Paint.Align.CENTER);paint.setColor(Color.WHITE);
                paint.setTextSize(Math.min(dp(15),w/24));paint.setFakeBoldText(true);
                c.drawText("Hướng camera vào mã QR trên màn hình PC",w/2,y+side+dp(30),paint);
                paint.setFakeBoldText(false);paint.setTextSize(dp(13));paint.setColor(0xffdbe5ef);
                c.drawText("Đảm bảo hai thiết bị cùng mạng nội bộ",w/2,y+side+dp(54),paint);
                if(isShown()&&resumed&&!editing)postInvalidateDelayed(32);
            }
        };
        view.addView(overlay,-1,-1);
        TextView scanning=text("●  Đang quét mã QR…",16);scanning.setTextColor(0xff65caff);root.addView(scanning,-1,dp(44));
        TextView manual=text("Không quét được mã? Nhập mã thủ công",14);manual.setTextColor(0xff65caff);root.addView(manual,-1,dp(44));
        manual.setOnClickListener(v->{
            editing=true;camera.pause();
            EditText input=new EditText(this);input.setHint("Dán mã ghép nối từ PC");input.setMaxLines(4);
            var dialog=new AlertDialog.Builder(this).setTitle("Nhập mã thủ công").setView(input)
                .setNegativeButton("Hủy",null).setPositiveButton("Kết nối",(d,b)->accept(input.getText().toString().trim())).create();
            dialog.setOnDismissListener(d->{editing=false;if(!isFinishing()&&resumed){camera.resume();overlay.invalidate();}});dialog.show();
        });
        setContentView(root);camera.decodeSingle(result->accept(result.getText()));
    }
    protected void onResume(){super.onResume();resumed=true;if(!editing)camera.resume();}
    protected void onPause(){resumed=false;camera.pause();super.onPause();}
}
