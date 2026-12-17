using Flicked.Api.Controllers;
using Flicked.Api.Data;
using Flicked.Api.Models;
using Flicked.Api.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Flicked.Api.Tests;

/* Party codes: a way into a party that needs no friendship, only the code.

   Against a real database for the same reason as PartyTests: the code's
   uniqueness is an index, and the last seat in a party is a race. */
[Collection("pool")]
public class PartyCodeTests(PoolFixture fixture)
{
    private static Parties NewParties(FlickedDbContext db) => new(db);

    private async Task<string> CodeAsync(Player leader, bool fresh = false)
    {
        await using var db = fixture.NewContext();
        var (problem, code) = await NewParties(db).CodeAsync(leader.Id, fresh);
        Assert.Equal(Parties.Problem.None, problem);
        return code!;
    }

    private async Task<Parties.Problem> JoinAsync(Player player, string code)
    {
        await using var db = fixture.NewContext();
        return await NewParties(db).JoinByCodeAsync(player.Id, code);
    }

    private async Task<int> SizeAsync(int partyId)
    {
        await using var db = fixture.NewContext();
        return await db.PartyMembers.CountAsync(m => m.PartyId == partyId);
    }

    /// Asking twice is asking for the code, not for a new one.
    [Fact]
    public async Task The_leader_gets_a_code_and_the_same_one_again()
    {
        await fixture.ResetMatchmakingAsync();
        var players = await fixture.AddPlayersAsync(2, rating: 1500);
        await fixture.AddPartyAsync(players);

        var code = await CodeAsync(players[0]);

        Assert.Equal(Parties.CodeLength, code.Length);
        Assert.All(code, c => Assert.Contains(c, Parties.CodeAlphabet));
        Assert.Equal(code, await CodeAsync(players[0]));
    }

    /// A new code is how a leader takes back one that went too far.
    [Fact]
    public async Task A_new_code_retires_the_old_one()
    {
        await fixture.ResetMatchmakingAsync();
        var players = await fixture.AddPlayersAsync(3, rating: 1500);
        var party = await fixture.AddPartyAsync([players[0]]);

        var old = await CodeAsync(players[0]);
        var fresh = await CodeAsync(players[0], fresh: true);

        Assert.NotEqual(old, fresh);
        Assert.Equal(Parties.Problem.NoSuchCode, await JoinAsync(players[1], old));
        Assert.Equal(Parties.Problem.None, await JoinAsync(players[2], fresh));
        Assert.Equal(2, await SizeAsync(party.Id));
    }

    [Fact]
    public async Task Only_the_leader_gets_or_replaces_the_code()
    {
        await fixture.ResetMatchmakingAsync();
        var players = await fixture.AddPlayersAsync(2, rating: 1500);
        await fixture.AddPartyAsync(players);

        await using var db = fixture.NewContext();
        var parties = NewParties(db);

        Assert.Equal(Parties.Problem.NotLeader, (await parties.CodeAsync(players[1].Id)).Problem);
        Assert.Equal(Parties.Problem.NotLeader, (await parties.CodeAsync(players[1].Id, fresh: true)).Problem);
    }

    /// The same as inviting: a code has to belong to a party, so one is made.
    [Fact]
    public async Task A_solo_player_gets_a_party_of_one_with_a_code()
    {
        await fixture.ResetMatchmakingAsync();
        var player = (await fixture.AddPlayersAsync(1, rating: 1500))[0];

        var code = await CodeAsync(player);

        await using var check = fixture.NewContext();
        var party = await check.Parties.Include(p => p.Members).SingleAsync(p => p.LeaderId == player.Id);
        Assert.Equal(code, party.Code);
        Assert.Equal([player.Id], party.Members.Select(m => m.PlayerId));
    }

    /* Joining by code is accepting an invite nobody had to send: you leave the
       party you were in, and it carries on without you under its next leader. */
    [Fact]
    public async Task Joining_by_code_moves_you_out_of_your_old_party()
    {
        await fixture.ResetMatchmakingAsync();
        var hosts = await fixture.AddPlayersAsync(2, rating: 1500);
        var guests = await fixture.AddPlayersAsync(2, rating: 1500);
        var party = await fixture.AddPartyAsync(hosts);
        var old = await fixture.AddPartyAsync(guests);

        Assert.Equal(Parties.Problem.None, await JoinAsync(guests[0], await CodeAsync(hosts[0])));

        await using var check = fixture.NewContext();
        Assert.Equal(party.Id, (await check.PartyMembers.SingleAsync(m => m.PlayerId == guests[0].Id)).PartyId);
        Assert.Equal(1, await SizeAsync(old.Id));
        Assert.Equal(guests[1].Id, (await check.Parties.SingleAsync(p => p.Id == old.Id)).LeaderId);
    }

    [Fact]
    public async Task A_full_party_refuses_a_code()
    {
        await fixture.ResetMatchmakingAsync();
        var members = await fixture.AddPlayersAsync(Parties.MaxMembers, rating: 1500);
        var outsider = (await fixture.AddPlayersAsync(1, rating: 1500))[0];
        var party = await fixture.AddPartyAsync(members);

        Assert.Equal(Parties.Problem.PartyFull, await JoinAsync(outsider, await CodeAsync(members[0])));
        Assert.Equal(Parties.MaxMembers, await SizeAsync(party.Id));
    }

    [Fact]
    public async Task Your_own_party_code_is_refused()
    {
        await fixture.ResetMatchmakingAsync();
        var players = await fixture.AddPlayersAsync(2, rating: 1500);
        await fixture.AddPartyAsync(players);
        var code = await CodeAsync(players[0]);

        Assert.Equal(Parties.Problem.OwnParty, await JoinAsync(players[0], code));
        Assert.Equal(Parties.Problem.OwnParty, await JoinAsync(players[1], code));
    }

    /// Unused, and not even shaped like a code: both are simply not found.
    [Theory]
    [InlineData("ZZZZZZ")]
    [InlineData("O0O0O0")]
    [InlineData("ABC")]
    [InlineData("../../api")]
    public async Task An_unknown_code_is_not_found(string code)
    {
        await fixture.ResetMatchmakingAsync();
        var player = (await fixture.AddPlayersAsync(1, rating: 1500))[0];

        Assert.Equal(Parties.Problem.NoSuchCode, await JoinAsync(player, code));
    }

    /// Typed from a screenshot or read out on a call, so case is not a reason to fail.
    [Fact]
    public async Task A_lowercase_code_works()
    {
        await fixture.ResetMatchmakingAsync();
        var players = await fixture.AddPlayersAsync(2, rating: 1500);
        var party = await fixture.AddPartyAsync([players[0]]);

        Assert.Equal(Parties.Problem.None,
            await JoinAsync(players[1], $" {(await CodeAsync(players[0])).ToLowerInvariant()} "));
        Assert.Equal(2, await SizeAsync(party.Id));
    }

    /* The same rule as an invite: a party that gains a member is not the party
       that joined the queue. */
    [Fact]
    public async Task Joining_by_code_takes_a_queued_party_out_of_the_queue()
    {
        await fixture.ResetMatchmakingAsync();
        var players = await fixture.AddPlayersAsync(3, rating: 1500);
        await fixture.QueuePartyAsync([players[0], players[1]]);

        Assert.Equal(Parties.Problem.None, await JoinAsync(players[2], await CodeAsync(players[0])));

        await using var check = fixture.NewContext();
        Assert.Empty(await check.Queue.ToListAsync());
    }

    /* A code goes out to a whole call at once, so two people taking the last
       seat in the same instant is ordinary. Exactly one of them gets it, and
       the party never holds more than a team. */
    [Fact]
    public async Task Two_joins_racing_for_the_last_seat_seat_one_player()
    {
        await fixture.ResetMatchmakingAsync();
        var members = await fixture.AddPlayersAsync(Parties.MaxMembers - 1, rating: 1500);
        var racers = await fixture.AddPlayersAsync(2, rating: 1500);
        var party = await fixture.AddPartyAsync(members);
        var code = await CodeAsync(members[0]);

        // two connections, or the race is serialised before it starts
        await using var one = fixture.NewContext();
        await using var two = fixture.NewContext();
        var answers = await Task.WhenAll(
            NewParties(one).JoinByCodeAsync(racers[0].Id, code),
            NewParties(two).JoinByCodeAsync(racers[1].Id, code));

        Assert.Single(answers, a => a == Parties.Problem.None);
        Assert.Single(answers, a => a == Parties.Problem.PartyFull);
        Assert.Equal(Parties.MaxMembers, await SizeAsync(party.Id));
    }

    [Fact]
    public async Task The_code_goes_with_the_party()
    {
        await fixture.ResetMatchmakingAsync();
        var players = await fixture.AddPlayersAsync(2, rating: 1500);
        await fixture.AddPartyAsync([players[0]]);
        var code = await CodeAsync(players[0]);

        await using (var db = fixture.NewContext())
            await NewParties(db).RemoveMemberAsync(players[0].Id, players[0].Id);

        Assert.Equal(Parties.Problem.NoSuchCode, await JoinAsync(players[1], code));
    }

    /// The party is the same party under its next leader, so its code is too.
    [Fact]
    public async Task The_code_survives_a_change_of_leader()
    {
        await fixture.ResetMatchmakingAsync();
        var players = await fixture.AddPlayersAsync(2, rating: 1500);
        await fixture.AddPartyAsync(players);
        var code = await CodeAsync(players[0]);

        await using (var db = fixture.NewContext())
            await NewParties(db).RemoveMemberAsync(players[0].Id, players[0].Id);

        Assert.Equal(code, await CodeAsync(players[1]));
    }

    /* The launcher learns the code from the poll it already makes, so the poll
       has to carry it - to the leader only - and a new code has to count as a
       change, or the leader keeps showing the dead one behind a 304. */
    [Fact]
    public async Task The_social_poll_shows_the_leader_the_code_and_a_new_one_is_a_change()
    {
        await fixture.ResetMatchmakingAsync();
        var players = await fixture.AddPlayersAsync(2, rating: 1500);
        await fixture.AddPartyAsync(players);
        var code = await CodeAsync(players[0]);

        await using var db = fixture.NewContext();

        var leader = await fixture.AsAsync<SocialController>(db, players[0]);
        var seen = Assert.IsType<SocialController.SocialState>(
            Assert.IsType<OkObjectResult>(await leader.State(default)).Value);
        Assert.Equal(code, seen.Party!.Code);
        var etag = leader.Response.Headers.ETag.ToString();

        var member = await fixture.AsAsync<SocialController>(db, players[1]);
        var theirs = Assert.IsType<SocialController.SocialState>(
            Assert.IsType<OkObjectResult>(await member.State(default)).Value);
        Assert.Null(theirs.Party!.Code);

        var fresh = await CodeAsync(players[0], fresh: true);

        var again = await fixture.AsAsync<SocialController>(db, players[0]);
        again.Request.Headers.IfNoneMatch = etag;
        var now = Assert.IsType<SocialController.SocialState>(
            Assert.IsType<OkObjectResult>(await again.State(default)).Value);
        Assert.Equal(fresh, now.Party!.Code);
    }
}
