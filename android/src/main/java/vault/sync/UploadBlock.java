package vault.sync;

import java.io.EOFException;
import java.io.IOException;
import java.io.InputStream;

final class UploadBlock {
    private UploadBlock() {}

    // Media providers can return short reads; avoid a network round trip for each.
    static int read(InputStream in, byte[] buffer, long remaining) throws IOException {
        int length=(int)Math.min(buffer.length,remaining);
        for(int pos=0;pos<length;){
            int n=in.read(buffer,pos,length-pos);
            if(n<=0)throw new EOFException();
            pos+=n;
        }
        return length;
    }
}
