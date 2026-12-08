using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace TicketBooking.Api.Modules.Events;

public sealed class Event
{
    public Guid Id { get; set; }

    public string Name { get; set; } = default!;

    public string Venue { get; set; } = default!;

    public DateTimeOffset StartsAt { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public List<Seat> Seats { get; set; } = [];
}

internal sealed class EventConfiguration : IEntityTypeConfiguration<Event>
{
    public void Configure(EntityTypeBuilder<Event> builder)
    {
        builder.HasKey(e => e.Id);
        builder.Property(e => e.Name).HasMaxLength(200).IsRequired();
        builder.Property(e => e.Venue).HasMaxLength(200).IsRequired();
        builder.HasMany(e => e.Seats).WithOne().HasForeignKey(s => s.EventId).OnDelete(DeleteBehavior.Cascade);
        builder.HasIndex(e => e.StartsAt);
    }
}
