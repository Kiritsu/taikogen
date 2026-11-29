using NUnit.Framework;

namespace TaikoMapper.Agent.Tests;

public class OsuImportTests
{
    [Test]
    public void Kept_mapsets_never_overwrite_each_other()
    {
        var folder = Path.Combine(Path.GetTempPath(), $"taiko-kept-{Guid.NewGuid():N}");
        var source = Path.GetTempFileName();
        try
        {
            var first = OsuImport.Keep(source, folder, "Band - Song.osz");
            var second = OsuImport.Keep(source, folder, "Band - Song.osz");
            var third = OsuImport.Keep(source, folder, "Band - Song.osz");

            Assert.That(new[] { first, second, third }.Select(Path.GetFileName),
                Is.EqualTo(new[] { "Band - Song.osz", "Band - Song (2).osz", "Band - Song (3).osz" }));
        }
        finally
        {
            File.Delete(source);
            if (Directory.Exists(folder))
                Directory.Delete(folder, recursive: true);
        }
    }
}
