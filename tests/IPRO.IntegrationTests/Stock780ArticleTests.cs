using System.Linq;
using System.Threading.Tasks;
using IPRO.DataAccess;
using IPRO.Entities;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IPRO.IntegrationTests;

// 780: an article's cover from the stock library. In StorageAndTruthTests' class for its adviser and controller.
public partial class StorageAndTruthTests
{
    [Fact]
    public async Task An_article_takes_a_stock_picture_by_its_number_and_it_costs_the_adviser_no_storage()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        // At the limit already: a file would be refused, the library's picture is not the adviser's file.
        var seed = await SeedAgentAsync(db, limitMb: 1, usedDocumentBytes: 1024 * 1024);
        await StockPictures.AddMissingStartingPicturesAsync(db);
        var stock = await db.StockPictures.AsNoTracking().FirstAsync(p => p.Url == StockPictureSeed.Added[0].Url);

        var result = await NewController(db, seed.AgentId).Create(new Article { Title = "With a stock cover" }, null, stock.Id);
        Assert.IsType<RedirectToActionResult>(result);
        var article = await db.Articles.AsNoTracking().SingleAsync(a => a.AgentUserId == seed.AgentId);
        Assert.Equal(stock.Url, article.ImageUrl);
        Assert.Equal(0, article.ImageSizeBytes);

        // Another one replaces it on Edit; a hidden one, or a number that is no picture, changes nothing.
        var other = await db.StockPictures.AsNoTracking().FirstAsync(p => p.Url == StockPictureSeed.Added[1].Url);
        await NewController(db, seed.AgentId).Edit(new Article { Id = article.Id, Title = "With a stock cover" }, null, false, other.Id);
        Assert.Equal(other.Url, (await db.Articles.AsNoTracking().SingleAsync(a => a.Id == article.Id)).ImageUrl);

        var hidden = await db.StockPictures.FirstAsync(p => p.Url == StockPictureSeed.Added[2].Url);
        hidden.IsHidden = true;
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        await NewController(db, seed.AgentId).Edit(new Article { Id = article.Id, Title = "With a stock cover" }, null, false, hidden.Id);
        await NewController(db, seed.AgentId).Edit(new Article { Id = article.Id, Title = "With a stock cover" }, null, false, int.MaxValue);
        Assert.Equal(other.Url, (await db.Articles.AsNoTracking().SingleAsync(a => a.Id == article.Id)).ImageUrl);

        // Taking the cover off leaves the library's picture where it is for everyone else.
        await NewController(db, seed.AgentId).Edit(new Article { Id = article.Id, Title = "With a stock cover" }, null, removeImage: true);
        Assert.Equal(string.Empty, (await db.Articles.AsNoTracking().SingleAsync(a => a.Id == article.Id)).ImageUrl);
        Assert.True(await BlobReferences.IsReferencedAsync(db, other.Url));
        Assert.Contains(await StockPictures.OfferedAsync(db), p => p.Id == other.Id);
    }
}
