using GameServer.Commands;
using GameServer.Modules.Identity;
using GameServer.Platform.Commands;
using Shouldly;

namespace GameServer.Platform.Web.Tests;

/// <summary>
/// Slice 022 T042 (FG-035, FG-036, FR-030..FR-034): <c>PreviewCommit</c> answers what the runner would commit — nothing for a
/// rejection even after the handler wrote, nothing (but every size) for an OK outcome that breaks a rule — and its violations are
/// <c>CheckCommit</c>'s. The Dev command's <c>dev_command</c> entry and the host parity are in <c>ReceiptParityTests</c>.
/// </summary>
public sealed class CommitPreviewTests
{
    private static CommandContextDouble Save() => CommandContextDouble.Create(KitProbeModule.SaveOperation, new IdentityModule(), new KitProbeModule());

    private static CommandContextDouble Size() => CommandContextDouble.Create(KitSizeModule.Operation, new KitSizeModule());

    private static byte[] Encode(object result) => System.Text.Encoding.UTF8.GetBytes((string)result);

    [Fact]
    public async Task A_handler_that_writes_then_rejects_commits_nothing_while_its_buffer_keeps_the_write()
    {
        // The claim already exists: the handler sets the notes, then rejects (the FG-036 case: grant, then reject).
        var context = Save().SeedClaim(KitProbeModule.ClaimCollection, "c1");

        var outcome = await new KitSaveHandler().HandleAsync(new KitSave("x", ClaimKey: "c1"), context);

        outcome.IsOk.ShouldBeFalse();
        context.Writes.ShouldNotBeEmpty("Writes is the handler's buffer");
        var preview = context.PreviewCommit(outcome, Encode);
        preview.ShouldSatisfyAllConditions(
            p => p.Commits.ShouldBeFalse(),
            p => p.Violations.ShouldBeEmpty(),
            p => p.Writes.ShouldBeEmpty(),
            p => p.Outbox.ShouldBeEmpty(),
            p => p.Claims.ShouldBeEmpty(),
            p => p.ResultBytes.ShouldBeNull(),
            p => p.ReceiptBytes.ShouldBeNull(),
            p => p.Aggregates.ShouldBeEmpty(),
            p => p.OutputLimitsChecked.ShouldBeFalse());
        context.PreviewCommit(outcome).Commits.ShouldBeFalse("the overload without the encoder agrees");
    }

    [Fact]
    public async Task An_ok_outcome_lists_what_commits_with_every_size()
    {
        var context = Save().Seed(KitProbeModule.Notes, new KitNotes { Text = "old", Count = 1 });

        var outcome = await new KitSaveHandler().HandleAsync(new KitSave("new", ClaimKey: "c1", Analytics: true), context);
        var preview = context.PreviewCommit(outcome, Encode);

        preview.Commits.ShouldBeTrue();
        preview.Violations.ShouldBeEmpty();
        preview.Writes.ShouldBe(context.Writes);
        preview.Outbox.ShouldBe(context.Outbox);
        preview.Claims.ShouldBe(context.Claims);
        preview.ResultBytes.ShouldBe(3);
        preview.ReceiptBytes.ShouldNotBeNull().ShouldBeGreaterThan(0);
        preview.Aggregates.ShouldHaveSingleItem().ShouldSatisfyAllConditions(
            a => a.AggregateId.ShouldBe(KitProbeModule.Notes),
            a => a.DocumentBytes.ShouldBeGreaterThan(0));

        preview.OutputLimitsChecked.ShouldBeTrue();
        var withoutEncoder = context.PreviewCommit(outcome);
        withoutEncoder.Commits.ShouldBeTrue();
        withoutEncoder.OutputLimitsChecked.ShouldBeFalse();
        withoutEncoder.ResultBytes.ShouldBeNull();
        withoutEncoder.ReceiptBytes.ShouldBeNull();
        withoutEncoder.Aggregates.ShouldBe(preview.Aggregates);
    }

    [Fact]
    public async Task An_aggregate_over_hard_bytes_commits_nothing_reports_its_size_and_the_check_line()
    {
        var context = Size();
        var outcome = await new KitSizeHandler().HandleAsync(new KitSize(NoteLength: KitSizeModule.HardBytes), context);

        var preview = context.PreviewCommit(outcome, Encode);

        preview.Commits.ShouldBeFalse();
        preview.Violations.ShouldBe(context.CheckCommit(outcome, Encode));
        var size = preview.Aggregates.ShouldHaveSingleItem();
        size.DocumentBytes.ShouldBeGreaterThan(KitSizeModule.HardBytes);
        size.WarnBytes.ShouldBe(KitSizeModule.WarnBytes);
        size.HardBytes.ShouldBe(KitSizeModule.HardBytes);
        preview.Violations.ShouldHaveSingleItem().ShouldStartWith($"Command 'kit.size' would store aggregate 'kit_sized' as {size.DocumentBytes} bytes;");
        preview.Writes.ShouldBeEmpty();
        preview.Outbox.ShouldBeEmpty();
        preview.ResultBytes.ShouldBe(1);
        preview.ReceiptBytes.ShouldNotBeNull();
    }

    [Fact]
    public async Task A_result_or_receipt_over_its_limit_commits_nothing_and_reports_the_sizes()
    {
        var result = Size().WithCommandSettings(new CommandSettings { ResultCompactMaxBytes = 10 });
        var resultOutcome = await new KitSizeHandler().HandleAsync(new KitSize(NoteLength: 5, ResultLength: 11), result);
        var receipt = Size().WithCommandSettings(new CommandSettings { ReceiptMaxBytes = 1 });
        var receiptOutcome = await new KitSizeHandler().HandleAsync(new KitSize(NoteLength: 5), receipt);

        var overResult = result.PreviewCommit(resultOutcome, Encode);
        var overReceipt = receipt.PreviewCommit(receiptOutcome, Encode);

        overResult.Commits.ShouldBeFalse();
        overResult.ResultBytes.ShouldBe(11);
        overResult.Violations.ShouldBe(result.CheckCommit(resultOutcome, Encode));
        overResult.Violations.ShouldHaveSingleItem().ShouldStartWith("Command 'kit.size' result is 11 bytes; ResultCompactMaxBytes is 10:");
        overResult.Writes.ShouldBeEmpty();
        overResult.Aggregates.ShouldHaveSingleItem();
        var noEncoder = result.PreviewCommit(resultOutcome);
        noEncoder.Commits.ShouldBeTrue("without the encoder the result limit is not checked (review r1 m4)");
        noEncoder.OutputLimitsChecked.ShouldBeFalse();

        overReceipt.Commits.ShouldBeFalse();
        overReceipt.Violations.ShouldBe(receipt.CheckCommit(receiptOutcome, Encode));
        overReceipt.Violations.ShouldHaveSingleItem().ShouldStartWith($"Command 'kit.size' receipt would be {overReceipt.ReceiptBytes} bytes; ReceiptMaxBytes is 1:");
        overReceipt.Writes.ShouldBeEmpty();
    }

    [Fact]
    public async Task An_audit_rule_violation_commits_nothing()
    {
        var context = Save();
        var outcome = await new KitSaveHandler().HandleAsync(new KitSave("x", Audit: true), context);

        var preview = context.PreviewCommit(outcome);

        preview.Commits.ShouldBeFalse();
        preview.Violations.ShouldBe(context.CheckCommit(outcome));
        preview.Violations.ShouldHaveSingleItem().ShouldContain("audit entries; expected 0");
        preview.Outbox.ShouldBeEmpty();
        context.Outbox.Count.ShouldBe(2, "the buffer keeps the handler's entries");
    }

    [Fact]
    public void The_initializer_double_previews_with_its_own_call()
    {
        var context = Save();

        Should.Throw<InvalidOperationException>(context.PreviewAccountCreation)
            .Message.ShouldBe("The double of command 'kit.save' previews with PreviewCommit and checks with CheckCommit, not PreviewAccountCreation() or CheckAccountCreation().");
    }
}
