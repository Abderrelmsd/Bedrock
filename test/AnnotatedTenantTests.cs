using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;

namespace Bedrock.Tests;

/// <summary>A plain entity, as a domain model with no infrastructure references would declare it.</summary>
public class Note
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid TenantId { get; set; }
    public string Text { get; set; } = "";
}

public class Label
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string TenantId { get; set; } = "";
    public string Name { get; set; } = "";
}

public class NotesDb(DbContextOptions<NotesDb> options, ITenantContext tenant) : BedrockDbContext(options, tenant)
{
    public DbSet<Note> Notes => Set<Note>();
    public DbSet<Label> Labels => Set<Label>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Note>(e => e.ToTable("notes").IsTenantScoped<Note, Guid>());
        modelBuilder.Entity<Label>(e => e.ToTable("labels").IsTenantScoped<Label, string>());
        base.OnModelCreating(modelBuilder);
    }
}

public class BadKeyDb(DbContextOptions<BadKeyDb> options, ITenantContext tenant) : BedrockDbContext(options, tenant)
{
    public DbSet<Note> Notes => Set<Note>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Note>().IsTenantScoped<Note, string>(); // Note.TenantId is a Guid
        base.OnModelCreating(modelBuilder);
    }
}

public class AnnotatedTenantTests
{
    private readonly InMemoryDatabaseRoot _root = new();
    private readonly string _db = Guid.NewGuid().ToString();
    private static readonly string TenantA = Guid.NewGuid().ToString();
    private static readonly string TenantB = Guid.NewGuid().ToString();

    private NotesDb Ctx(string? tenant, bool system = false)
    {
        var tc = new FixedTenantContext(tenant, system);
        var options = new DbContextOptionsBuilder<NotesDb>().UseInMemoryDatabase(_db, _root)
            .AddInterceptors(new TenantSaveChangesInterceptor(tc)).Options;
        return new NotesDb(options, tc);
    }

    [Fact]
    public async Task Marked_entities_are_stamped_and_filtered_like_interface_entities()
    {
        await using (var a = Ctx(TenantA)) { a.Notes.Add(new Note { Text = "a" }); a.Labels.Add(new Label { Name = "la" }); await a.SaveChangesAsync(); }
        await using (var b = Ctx(TenantB)) { b.Notes.Add(new Note { Text = "b" }); await b.SaveChangesAsync(); }

        await using var qa = Ctx(TenantA);
        var notes = await qa.Notes.ToListAsync();
        Assert.Equal(["a"], notes.Select(n => n.Text));
        Assert.Equal(Guid.Parse(TenantA), notes[0].TenantId);
        Assert.Equal(TenantA, (await qa.Labels.SingleAsync()).TenantId);

        await using var qb = Ctx(TenantB);
        Assert.Equal(["b"], (await qb.Notes.ToListAsync()).Select(n => n.Text));
        Assert.Empty(await qb.Labels.ToListAsync());

        await using var sys = Ctx(null, system: true);
        Assert.Equal(2, await sys.Notes.CountAsync());
    }

    [Fact]
    public async Task Marked_entities_refuse_other_tenants_and_reassignment()
    {
        await using (var a = Ctx(TenantA))
        {
            a.Notes.Add(new Note { Text = "x", TenantId = Guid.Parse(TenantB) });
            await Assert.ThrowsAsync<TenantViolationException>(() => a.SaveChangesAsync());
        }

        await using (var a = Ctx(TenantA)) { a.Notes.Add(new Note { Text = "a" }); await a.SaveChangesAsync(); }
        await using var ctx = Ctx(TenantA);
        var note = await ctx.Notes.SingleAsync();
        note.TenantId = Guid.Parse(TenantB);
        await Assert.ThrowsAsync<TenantViolationException>(() => ctx.SaveChangesAsync());
    }

    [Fact]
    public void Marked_entities_map_the_tenant_column_and_get_rls_in_the_schema_script()
    {
        var options = new DbContextOptionsBuilder<NotesDb>().UseNpgsql().Options;
        using var db = new NotesDb(options, FixedTenantContext.System);

        var note = db.GetService<IDesignTimeModel>().Model.FindEntityType(typeof(Note))!;
        Assert.Equal("tenant_id", note.FindProperty(nameof(Note.TenantId))!.GetColumnName());
        Assert.Equal(typeof(Guid), TenantModel.TenantKeyOf(note));

        var script = db.GenerateScript();
        Assert.Contains("ALTER TABLE \"public\".\"notes\" FORCE ROW LEVEL SECURITY;", script);
        Assert.Contains("NULLIF(current_setting('app.tenant_id', true), '')::uuid", script);
        Assert.Contains("ALTER TABLE \"public\".\"labels\" FORCE ROW LEVEL SECURITY;", script);
    }

    [Fact]
    public void A_tenant_property_of_the_wrong_type_fails_model_creation()
    {
        var options = new DbContextOptionsBuilder<BadKeyDb>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        using var db = new BadKeyDb(options, new FixedTenantContext("a"));
        var ex = Assert.Throws<BedrockException>(() => db.Model);
        Assert.Contains("needs a TenantId property of type String", ex.Message);
    }
}
