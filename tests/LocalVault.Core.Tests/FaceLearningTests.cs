using LocalVault.Core.AI;
using LocalVault.Core.Data;
using LocalVault.Core.Models;
using Xunit;

namespace LocalVault.Core.Tests;

public sealed class FaceLearningTests : IDisposable
{
    private readonly string _vaultRoot;
    private readonly VaultSession _session;

    public FaceLearningTests()
    {
        _vaultRoot = Path.Combine(Path.GetTempPath(), $"LocalVault_FaceLearn_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_vaultRoot);
        _session = VaultSession.Open(_vaultRoot);
    }

    public void Dispose()
    {
        _session.Dispose();
        try
        {
            SqliteConnectionFactory.ClearAllPools();
            if (Directory.Exists(_vaultRoot))
                Directory.Delete(_vaultRoot, recursive: true);
        }
        catch { }
    }

    private long InsertDummyMedia(string name)
    {
        var item = new MediaItem
        {
            OriginalFileName = name,
            RelativePath = $"media/{name}",
            Extension = ".jpg",
            Sha256 = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N"),
            FileSize = 1024,
            MediaType = MediaKind.Image,
            Width = 1000,
            Height = 1000,
            ImportedAtUtc = DateTime.UtcNow,
            DateTakenUtc = DateTime.UtcNow
        };
        return _session.Repository.InsertMedia(item);
    }

    private static float[] MakeUnitVector(int dim, int primaryAxis, float primaryWeight = 1f, int secondaryAxis = -1, float secondaryWeight = 0f)
    {
        var v = new float[dim];
        v[primaryAxis] = primaryWeight;
        if (secondaryAxis >= 0)
            v[secondaryAxis] = secondaryWeight;
        return ArcFaceRecognizer.L2Normalize(v);
    }

    [Fact]
    public void MultiPrototype_LearnsMergedAppearance_AndMatchesFutureFaces()
    {
        const int dim = 16;
        var repo = _session.Repository;
        // 4 ảnh chính diện (axis 0) đã gán vào Person A
        long personA = repo.CreatePerson("An");
        for (int i = 0; i < 4; i++)
        {
            long mid = InsertDummyMedia($"front_{i}.jpg");
            repo.InsertMediaFace(new MediaFaceRecord
            {
                MediaId = mid,
                PersonId = personA,
                BboxX = 0.2f, BboxY = 0.2f, BboxW = 0.3f, BboxH = 0.3f,
                Confidence = 0.95f,
                Embedding = MakeUnitVector(dim, primaryAxis: 0, primaryWeight: 0.98f, secondaryAxis: 1, secondaryWeight: 0.05f * i),
                AvatarRelativePath = $"thumbnails/faces/front_{i}.webp",
                IsManualOverride = true
            });
        }

        // 2 ảnh góc nghiêng / đeo kính (axis 2 — trực giao với axis 0) được người dùng gộp thủ công vào Person A
        long tempPerson = repo.CreatePerson(null);
        for (int i = 0; i < 2; i++)
        {
            long mid = InsertDummyMedia($"glasses_{i}.jpg");
            repo.InsertMediaFace(new MediaFaceRecord
            {
                MediaId = mid,
                PersonId = tempPerson,
                BboxX = 0.2f, BboxY = 0.2f, BboxW = 0.3f, BboxH = 0.3f,
                Confidence = 0.92f,
                Embedding = MakeUnitVector(dim, primaryAxis: 2, primaryWeight: 0.98f, secondaryAxis: 3, secondaryWeight: 0.04f * i),
                AvatarRelativePath = $"thumbnails/faces/glasses_{i}.webp"
            });
        }
        repo.MergePeople(tempPerson, personA);

        // Một ảnh mới chưa phân nhóm chụp cùng kiểu đeo kính (axis 2)
        long newMid = InsertDummyMedia("glasses_new.jpg");
        long newFaceId = repo.InsertMediaFace(new MediaFaceRecord
        {
            MediaId = newMid,
            PersonId = null,
            BboxX = 0.2f, BboxY = 0.2f, BboxW = 0.3f, BboxH = 0.3f,
            Confidence = 0.93f,
            Embedding = MakeUnitVector(dim, primaryAxis: 2, primaryWeight: 0.99f, secondaryAxis: 3, secondaryWeight: 0.02f),
            AvatarRelativePath = "thumbnails/faces/glasses_new.webp"
        });

        _session.AiScanner.ClusterUnassignedFacesDetailed();

        var assigned = repo.GetAllFacesForClustering().Single(f => f.Id == newFaceId);
        Assert.Equal(personA, assigned.PersonId);
    }

    [Fact]
    public void NegativeFeedback_BlocksLookalikeFromRejoiningPerson()
    {
        const int dim = 16;
        var repo = _session.Repository;
        long personA = repo.CreatePerson("Binh");
        for (int i = 0; i < 3; i++)
        {
            long mid = InsertDummyMedia($"binh_{i}.jpg");
            repo.InsertMediaFace(new MediaFaceRecord
            {
                MediaId = mid,
                PersonId = personA,
                BboxX = 0.2f, BboxY = 0.2f, BboxW = 0.3f, BboxH = 0.3f,
                Confidence = 0.95f,
                Embedding = MakeUnitVector(dim, primaryAxis: 0, primaryWeight: 1f),
                AvatarRelativePath = $"thumbnails/faces/binh_{i}.webp",
                IsManualOverride = true
            });
        }

        // Một người giống (sim ~0.70 với Binh) từng bị gán nhầm vào Binh, rồi người dùng bấm "Gỡ khỏi người này"
        long lookalikeMid1 = InsertDummyMedia("lookalike_1.jpg");
        var lookalikeVec = MakeUnitVector(dim, primaryAxis: 0, primaryWeight: 0.70f, secondaryAxis: 4, secondaryWeight: 0.71f);
        repo.InsertMediaFace(new MediaFaceRecord
        {
            MediaId = lookalikeMid1,
            PersonId = personA,
            BboxX = 0.2f, BboxY = 0.2f, BboxW = 0.3f, BboxH = 0.3f,
            Confidence = 0.94f,
            Embedding = lookalikeVec,
            AvatarRelativePath = "thumbnails/faces/lookalike_1.webp"
        });
        repo.RemoveMediaFromPerson(personA, lookalikeMid1);

        // Ảnh mới khác của cùng người giống đó (chưa gán) -> AI phải chặn, KHÔNG gán vào personA!
        long lookalikeMid2 = InsertDummyMedia("lookalike_2.jpg");
        long lookalikeFace2 = repo.InsertMediaFace(new MediaFaceRecord
        {
            MediaId = lookalikeMid2,
            PersonId = null,
            BboxX = 0.2f, BboxY = 0.2f, BboxW = 0.3f, BboxH = 0.3f,
            Confidence = 0.94f,
            Embedding = MakeUnitVector(dim, primaryAxis: 0, primaryWeight: 0.69f, secondaryAxis: 4, secondaryWeight: 0.72f),
            AvatarRelativePath = "thumbnails/faces/lookalike_2.webp"
        });

        _session.AiScanner.ClusterUnassignedFacesDetailed();

        var face2 = repo.GetAllFacesForClustering().Single(f => f.Id == lookalikeFace2);
        Assert.NotEqual(personA, face2.PersonId);
    }

    [Fact]
    public void SetPersonCoverFace_PersistsAndListsCurrentFirst()
    {
        const int dim = 16;
        var repo = _session.Repository;
        long personId = repo.CreatePerson("Chi");
        long m1 = InsertDummyMedia("c1.jpg");
        long m2 = InsertDummyMedia("c2.jpg");

        long f1 = repo.InsertMediaFace(new MediaFaceRecord
        {
            MediaId = m1,
            PersonId = personId,
            BboxX = 0.1f, BboxY = 0.1f, BboxW = 0.5f, BboxH = 0.5f,
            Confidence = 0.95f,
            Embedding = MakeUnitVector(dim, 0),
            AvatarRelativePath = "thumbnails/faces/c1.webp"
        });
        long f2 = repo.InsertMediaFace(new MediaFaceRecord
        {
            MediaId = m2,
            PersonId = personId,
            BboxX = 0.2f, BboxY = 0.2f, BboxW = 0.2f, BboxH = 0.2f,
            Confidence = 0.90f,
            Embedding = MakeUnitVector(dim, 0),
            AvatarRelativePath = "thumbnails/faces/c2.webp"
        });

        repo.SetPersonCoverFace(personId, f2);

        var options = repo.GetFaceAvatarsForPerson(personId);
        Assert.Equal(2, options.Count);
        Assert.Equal(f2, options[0].FaceId);
        Assert.True(options[0].IsCurrentCover);
        Assert.False(options[1].IsCurrentCover);

        var group = repo.GetPeopleGroups(includeHidden: true, includeSingletons: true).Single(p => p.Id == personId);
        Assert.Equal(f2, group.CoverFaceId);
        Assert.Equal("thumbnails/faces/c2.webp", group.CoverAvatarRelativePath);
    }

    [Fact]
    public void MergePeople_PreservesManualCover_RegardlessOfMergeDirection()
    {
        const int dim = 16;
        var repo = _session.Repository;
        long personA = repo.CreatePerson("CustomCoverOwner");
        long mA = InsertDummyMedia("a1.jpg");
        long fA = repo.InsertMediaFace(new MediaFaceRecord
        {
            MediaId = mA,
            PersonId = personA,
            BboxX = 0.2f, BboxY = 0.2f, BboxW = 0.3f, BboxH = 0.3f,
            Confidence = 0.95f,
            Embedding = MakeUnitVector(dim, 0),
            AvatarRelativePath = "thumbnails/faces/a1.webp"
        });
        repo.SetPersonCoverFace(personA, fA);

        long personB = repo.CreatePerson(null);
        long mB = InsertDummyMedia("b1.jpg");
        long fB = repo.InsertMediaFace(new MediaFaceRecord
        {
            MediaId = mB,
            PersonId = personB,
            BboxX = 0.2f, BboxY = 0.2f, BboxW = 0.3f, BboxH = 0.3f,
            Confidence = 0.95f,
            Embedding = MakeUnitVector(dim, 0),
            AvatarRelativePath = "thumbnails/faces/b1.webp"
        });

        // Kể cả khi gộp A (có ảnh bìa thủ công + tên) vào B (không có ảnh bìa thủ công) -> B phải kế thừa ảnh bìa & tên của A!
        repo.MergePeople(personA, personB);

        var merged = repo.GetPeopleGroups(includeHidden: true, includeSingletons: true).Single(p => p.Id == personB);
        Assert.Equal(fA, merged.CoverFaceId);
        Assert.Equal("thumbnails/faces/a1.webp", merged.CoverAvatarRelativePath);
        Assert.Equal("CustomCoverOwner", merged.Name);
    }

    [Fact]
    public void MovePersonToBottom_And_DismissPersonGroup_WorkCorrectly()
    {
        const int dim = 16;
        var repo = _session.Repository;

        long p1 = repo.CreatePerson(null);
        long p2 = repo.CreatePerson(null);
        long p3 = repo.CreatePerson(null);

        // p1 có 3 ảnh (đầu danh sách), p2 có 2 ảnh, p3 có 1 ảnh
        for (int i = 0; i < 3; i++)
            repo.InsertMediaFace(new MediaFaceRecord { MediaId = InsertDummyMedia($"p1_{i}.jpg"), PersonId = p1, BboxX = 0.2f, BboxY = 0.2f, BboxW = 0.3f, BboxH = 0.3f, Confidence = 0.95f, Embedding = MakeUnitVector(dim, 0), AvatarRelativePath = "a.webp" });
        for (int i = 0; i < 2; i++)
            repo.InsertMediaFace(new MediaFaceRecord { MediaId = InsertDummyMedia($"p2_{i}.jpg"), PersonId = p2, BboxX = 0.2f, BboxY = 0.2f, BboxW = 0.3f, BboxH = 0.3f, Confidence = 0.95f, Embedding = MakeUnitVector(dim, 1), AvatarRelativePath = "b.webp" });
        long p3Media = InsertDummyMedia("p3_0.jpg");
        repo.InsertMediaFace(new MediaFaceRecord { MediaId = p3Media, PersonId = p3, BboxX = 0.2f, BboxY = 0.2f, BboxW = 0.3f, BboxH = 0.3f, Confidence = 0.95f, Embedding = MakeUnitVector(dim, 2), AvatarRelativePath = "c.webp" });

        // Đưa p1 (nhiều ảnh nhất) xuống cuối -> phải nằm sau cả p2 và p3!
        int order = repo.MovePersonToBottom(p1);
        Assert.True(order > 0);
        var groups = repo.GetPeopleGroups(includeHidden: false, includeSingletons: true);
        Assert.Equal(p1, groups[^1].Id);
        Assert.True(groups[^1].IsDemoted);

        // Loại bỏ p3 -> xóa khỏi people, giữ nguyên ảnh gốc, và không tự gom lại khi chạy clustering!
        repo.DismissPersonGroup(p3);
        Assert.NotNull(repo.GetMediaById(p3Media));
        Assert.DoesNotContain(repo.GetPeopleGroups(includeHidden: true, includeSingletons: true), g => g.Id == p3);

        _session.AiScanner.ClusterUnassignedFacesDetailed();
        var afterCluster = repo.GetPeopleGroups(includeHidden: true, includeSingletons: true);
        Assert.Equal(2, afterCluster.Count);
    }
}
