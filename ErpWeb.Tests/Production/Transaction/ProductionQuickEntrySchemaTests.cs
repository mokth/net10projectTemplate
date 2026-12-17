using ErpWeb.Core.Menus;
using ErpWeb.Core.Settings;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.Production;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;

namespace ErpWeb.Tests.Production.Transaction;

[Trait(TestCategories.Name, TestCategories.Production)]
public sealed class ProductionQuickEntrySchemaTests
{
    private static readonly IModel Model = BuildModel();

    private static IModel BuildModel()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlServer("Server=(localdb)\\ModelOnly;Database=ModelOnly;Trusted_Connection=True;TrustServerCertificate=True;")
            .Options;
        using var db = new AppDbContext(options);
        return db.GetService<IDesignTimeModel>().Model;
    }

    [Fact]
    public void Create_intent_table_has_unique_scope_index_and_no_fk_blocking_draft_delete()
    {
        var entity = Model.FindEntityType(typeof(ProductionQuickEntryCreateIntent))
            ?? throw new InvalidOperationException("ProductionQuickEntryCreateIntent is not mapped.");
        Assert.Equal("PrQuickEntryCreateIntent", entity.GetTableName());

        var indexes = entity.GetIndexes().ToDictionary(x => x.GetDatabaseName()!);
        Assert.True(indexes.ContainsKey("UQ_PrQuickEntryCreateIntent_Scope_Kind_Request"));
        Assert.True(indexes["UQ_PrQuickEntryCreateIntent_Scope_Kind_Request"].IsUnique);
        Assert.True(indexes.ContainsKey("IX_PrQuickEntryCreateIntent_Doc"));

        // Permanent create tombstone must never block normal draft deletion via a restrictive FK.
        Assert.Empty(entity.GetForeignKeys());
    }

    [Fact]
    public void Batch_action_and_working_draft_tables_are_mapped_with_rowversion_and_restrict_delete()
    {
        var batch = Model.FindEntityType(typeof(ProductionQuickEntryBatch))!;
        Assert.Equal("PrQuickEntryBatch", batch.GetTableName());
        Assert.True(batch.FindProperty(nameof(ProductionQuickEntryBatch.RowVersion))!.IsConcurrencyToken);

        var action = Model.FindEntityType(typeof(ProductionQuickEntryAction))!;
        Assert.Equal("PrQuickEntryAction", action.GetTableName());
        Assert.True(action.FindProperty(nameof(ProductionQuickEntryAction.RowVersion))!.IsConcurrencyToken);
        var fk = Assert.Single(action.GetForeignKeys());
        Assert.Equal(DeleteBehavior.Restrict, fk.DeleteBehavior);

        var actionIndexes = action.GetIndexes().ToDictionary(x => x.GetDatabaseName()!);
        Assert.True(actionIndexes["UQ_PrQuickEntryAction_Key"].IsUnique);
        Assert.True(actionIndexes["UQ_PrQuickEntryAction_CreateRequest"].IsUnique);

        var draft = Model.FindEntityType(typeof(ProductionQuickEntryWorkingDraft))!;
        Assert.Equal("PrQuickEntryWorkingDraft", draft.GetTableName());
        var draftIndexes = draft.GetIndexes().ToDictionary(x => x.GetDatabaseName()!);
        Assert.True(draftIndexes["UQ_PrQuickEntryWorkingDraft_Scope_Owner_Kind"].IsUnique);
    }

    [Fact]
    public void Quick_entry_menu_code_and_opt_in_feature_setting_defaults_are_registered()
    {
        Assert.Equal("PLN_PRODUCTION_QUICK_ENTRY", MenuCodes.PlanningProductionQuickEntry);
        Assert.Equal("false", AppSettingCatalogue.ProductionQuickEntryEnabled.DefaultValue);
        Assert.Equal(AppSettingScope.Company | AppSettingScope.Branch, AppSettingCatalogue.ProductionQuickEntryEnabled.AllowedScopes);
        Assert.Contains(AppSettingCatalogue.ProductionQuickEntryEnabled, AppSettingCatalogue.All);
    }
}
