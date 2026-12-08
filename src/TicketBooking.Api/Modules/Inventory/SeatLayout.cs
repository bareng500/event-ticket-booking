namespace TicketBooking.Api.Modules.Inventory;

/// <summary>Salonun bir bölümü: kaç sıra, sırada kaç koltuk, koltuk fiyatı.</summary>
public sealed record SectionLayout(string Name, int Rows, int SeatsPerRow, decimal Price);

public static class SeatLayout
{
    /// <summary>Bölüm tanımlarından koltuk envanterini üretir. Sıralar harfle adlandırılır (A, B, ... Z, AA ...).</summary>
    public static List<Seat> Generate(Guid eventId, IReadOnlyList<SectionLayout> sections)
    {
        var seats = new List<Seat>();
        foreach (var section in sections)
        {
            for (var row = 1; row <= section.Rows; row++)
            {
                var rowLabel = RowLabel(row);
                for (var number = 1; number <= section.SeatsPerRow; number++)
                {
                    seats.Add(new Seat
                    {
                        Id = Guid.NewGuid(),
                        EventId = eventId,
                        Section = section.Name.Trim(),
                        Row = rowLabel,
                        Number = number,
                        Price = section.Price,
                        Status = SeatStatus.Available
                    });
                }
            }
        }

        return seats;
    }

    private static string RowLabel(int index)
    {
        var label = string.Empty;
        while (index > 0)
        {
            index--;
            label = (char)('A' + index % 26) + label;
            index /= 26;
        }

        return label;
    }
}
