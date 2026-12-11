using CoppAddresd.Application.Features.Media;
using CoppAddresd.Application.Interfaces;
using CoppAddresd.Domain.Entities;
using CoppAddresd.Domain.Enums;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace CoppAddresd.UnitTests.Media;

/// <summary>
/// Regresión del incidente 10-12-2026: <see cref="UpdateMediaItemCommandHandler"/>
/// borraba de S3 la miniatura/archivo anterior aunque otras filas lo siguieran
/// referenciando (portada compartida por 47 medios). Ahora solo borra si
/// ninguna otra fila usa la clave como StorageKey o ThumbnailKey.
/// </summary>
public sealed class SharedBlobDeleteTests
{
    private const string OldThumb = "media/thumbnails/podcast-default.jpg";
    private const string NewThumb = "media/thumbnails/nueva.jpg";
    private const string OldFile = "media/podcasts/viejo.mp3";
    private const string NewFile = "media/podcasts/nuevo.mp3";

    private readonly InMemoryRepo _repository = new();
    private readonly IObjectStorageService _storage = Substitute.For<IObjectStorageService>();

    private UpdateMediaItemCommandHandler Handler() =>
        new(_repository, _storage, NullLogger<UpdateMediaItemCommandHandler>.Instance);

    private static MediaItem Medium(string storageKey, string? thumbnailKey) =>
        new()
        {
            Id = Guid.NewGuid(),
            Title = "Podcast",
            Author = "Equipo",
            MediaType = MediaType.Podcast,
            Category = MediaCategory.Biologia,
            StorageKey = storageKey,
            ThumbnailKey = thumbnailKey,
            ContentType = "audio/mpeg",
            Status = MediaStatus.Draft,
            SourceKind = "file",
        };

    private static UpdateMediaItemCommand Update(MediaItem item, string storageKey, string? thumbnailKey) =>
        new(item.Id, item.Title, null, item.Author, item.MediaType, item.Category, storageKey, thumbnailKey,
            "audio/mpeg", null, null, MediaStatus.Draft, 1, 0, 0);

    [Fact]
    public async Task SinOtrasReferencias_BorraObjetosReemplazados()
    {
        var item = Medium(OldFile, OldThumb);
        _repository.Items.Add(item);

        await Handler().Handle(Update(item, NewFile, NewThumb), CancellationToken.None);

        await _storage.Received(1).DeleteObjectAsync(OldThumb, Arg.Any<CancellationToken>());
        await _storage.Received(1).DeleteObjectAsync(OldFile, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task OtraFilaConMismaThumbnailKey_NoBorraLaPortada()
    {
        var item = Medium(OldFile, OldThumb);
        _repository.Items.Add(item);
        _repository.Items.Add(Medium("media/podcasts/otro.mp3", OldThumb));

        await Handler().Handle(Update(item, OldFile, NewThumb), CancellationToken.None);

        await _storage.DidNotReceive().DeleteObjectAsync(OldThumb, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task OtraFilaConMismaStorageKey_NoBorraElArchivo()
    {
        var item = Medium(OldFile, null);
        _repository.Items.Add(item);
        _repository.Items.Add(Medium(OldFile, null));

        await Handler().Handle(Update(item, NewFile, null), CancellationToken.None);

        await _storage.DidNotReceive().DeleteObjectAsync(OldFile, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ClaveUsadaComoStorageKeyEnOtraFila_NoBorraLaPortada()
    {
        // Referencia cruzada: la portada vieja es el archivo principal de otra fila.
        var item = Medium(OldFile, OldThumb);
        _repository.Items.Add(item);
        _repository.Items.Add(Medium(OldThumb, null));

        await Handler().Handle(Update(item, OldFile, NewThumb), CancellationToken.None);

        await _storage.DidNotReceive().DeleteObjectAsync(OldThumb, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task LaPropiaFilaNoCuentaComoReferencia()
    {
        // La fila usa la misma clave como archivo y portada: al reemplazar ambas,
        // su propia referencia no debe impedir el borrado.
        var item = Medium(OldThumb, OldThumb);
        _repository.Items.Add(item);

        await Handler().Handle(Update(item, NewFile, NewThumb), CancellationToken.None);

        Assert.Equal(0, _repository.LastCount);
        Assert.Equal(item.Id, _repository.LastExcludedId);
        await _storage.Received().DeleteObjectAsync(OldThumb, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task FalloDeStorage_NoAbortaLaActualizacion()
    {
        var item = Medium(OldFile, OldThumb);
        _repository.Items.Add(item);
        _storage.DeleteObjectAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new InvalidOperationException("s3 caído")));

        var result = await Handler().Handle(Update(item, NewFile, NewThumb), CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal(NewThumb, result.ThumbnailKey);
    }

    /// <summary>
    /// Doble en memoria: <see cref="CountOtherReferencesAsync"/> refleja la
    /// semántica de la consulta EF (Id distinto y StorageKey o ThumbnailKey).
    /// Como el handler muta la entidad antes de contar, se evalúa sobre el
    /// estado ya actualizado, igual que en base de datos tras el SaveChanges.
    /// </summary>
    private sealed class InMemoryRepo : IMediaItemRepository
    {
        public List<MediaItem> Items { get; } = [];
        public int? LastCount { get; private set; }
        public Guid? LastExcludedId { get; private set; }

        public Task<int> CountOtherReferencesAsync(string key, Guid excludeId, CancellationToken ct = default)
        {
            LastExcludedId = excludeId;
            LastCount = Items.Count(i => i.Id != excludeId && (i.StorageKey == key || i.ThumbnailKey == key));
            return Task.FromResult(LastCount.Value);
        }

        public Task<MediaItem?> GetByIdAsync(Guid id, CancellationToken ct = default) =>
            Task.FromResult(Items.FirstOrDefault(i => i.Id == id));

        public Task UpdateAsync(MediaItem item, CancellationToken ct = default) => Task.CompletedTask;

        public Task<MediaItem?> GetByStorageKeyAsync(string storageKey, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<MediaItem>> ListAsync(CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<(IReadOnlyList<MediaItem> Items, int Total)> SearchPageAsync(
            MediaItemsPageRequest request, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<MediaUsageSnapshot> GetUsageSnapshotAsync(CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<int> ReorderAsync(IReadOnlyList<ReorderMediaItemEntry> entries, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<MediaReferencesDto?> GetReferencesAsync(Guid mediaId, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyCollection<string>> GetAllStorageKeysAsync(CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<MediaItem> AddAsync(MediaItem item, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task DeleteAsync(MediaItem item, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }
}
