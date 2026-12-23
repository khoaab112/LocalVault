using LocalVault.Core.Sync;

namespace LocalVault.Core.Tests;

public class PhoneBatchTests
{
    [Fact]
    public async Task TwentyThousandSourcesOnlyNinetyFiveUploads()
    {
        var root = Path.Combine(Path.GetTempPath(), "vault-batch-" + Guid.NewGuid());
        try
        {
            using var vault = VaultSession.Open(root);
            vault.Config.ProtectOriginalMediaReadOnly = false;
            var store = new PhoneStore(vault);
            var phone = store.Authenticate(store.Pair("Load test"))!;
            phone = store.Configure(phone, [new Album("a", "Camera", 20000, 0)], phone.Revision, "a", true, null, false);
            byte[] pixel = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVQIHWP4z8DwHwAFgAI/ScLttAAAAABJRU5ErkJggg==");
            byte[] Bytes(int i) => [.. pixel, .. BitConverter.GetBytes(i)];
            Source[] files = Enumerable.Range(0, 20000).Select(i => new Source(i.ToString(), "a", i + ".png", pixel.Length + 4, 1700000000)).ToArray();
            string Hash(int i) => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Bytes(i)));
            vault.ConnectionFactory.ExecuteWriteTransaction((db, tx) =>
            {
                using var cmd = db.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO media_items(sha256,relative_path,original_file_name,media_type,extension,file_size,imported_at_utc,live_pair_key)
                    VALUES($hash,$path,$name,0,'.png',$size,datetime('now'),$id);
                    INSERT INTO phone_sources SELECT $phone,'a',$id,$name,$size,1700000000,$hash,$stamp,datetime('now') WHERE $history;
                    """;
                foreach (string key in new[] { "hash", "path", "name", "size", "id", "phone", "stamp", "history" }) cmd.Parameters.AddWithValue("$" + key, "");
                for (int i = 0; i < 19905; i++)
                {
                    string rel = "media/" + files[i].Name;
                    string path = vault.Paths.ToFullPath(rel);
                    File.WriteAllBytes(path, Bytes(i));
                    object[] args = [Hash(i), rel, files[i].Name, files[i].Size, files[i].Id, phone.Id, File.GetLastWriteTimeUtc(path).Ticks, i < 19900];
                    for (int k = 0; k < args.Length; k++) cmd.Parameters[k].Value = args[k];
                    cmd.ExecuteNonQuery();
                }
            });
            int uploads = 0, hashed = 0;
            foreach (var batch in files.Chunk(300))
            {
                var states = store.Compare(phone, batch, false);
                for (int j = 0; j < batch.Length; j++)
                {
                    if (states[j] == "saved") continue;
                    hashed++;
                    var i = int.Parse(batch[j].Id);
                    var f = batch[j] with { Hash = Hash(i) };
                    if ((await store.Begin(phone, f)).State != "send") continue;
                    Assert.Equal("saved", (await store.Append(phone, f, 0, Bytes(i))).State);
                    uploads++;
                }
            }
            Assert.Equal(100, hashed);
            Assert.Equal(95, uploads);
            foreach (var batch in files.Chunk(300)) Assert.All(store.Compare(phone, batch, false), state => Assert.Equal("saved", state));
        }
        finally { Directory.Delete(root, true); }
    }
}
