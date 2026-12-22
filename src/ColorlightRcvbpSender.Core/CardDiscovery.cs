namespace ColorlightRcvbpSender.Core;

public static class CardDiscovery
{
    public static IReadOnlyList<ReceiverInfo> Discover(string iface)
    {
        using var link = FrameTransport.Open(iface);
        var found = new Dictionary<int, ReceiverInfo>();
        for (var index = 0; index < 8; index++)
        {
            var frame = Protocol.DiscoverFrame(index);
            link.Send(frame);
            link.Send(frame);
            var heard = false;
            var deadline = DateTime.UtcNow + TimeSpan.FromMilliseconds(index == 0 ? 1200 : 400);
            while (DateTime.UtcNow < deadline)
            {
                var reply = link.Receive(TimeSpan.FromMilliseconds(150));
                if (reply is null)
                    continue;
                var card = Protocol.ParseResponse(reply, index);
                if (card is null)
                    continue;
                heard = true;
                found[card.Index] = card;
            }
            if (!heard)
                break;
        }

        return found.Values.OrderBy(card => card.Index).ToList();
    }
}
