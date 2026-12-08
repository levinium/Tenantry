using Tenantry.Core.Changes;
using Tenantry.Core.Directory;

namespace Tenantry.Demo;

/// <summary>Applies changes to the demo tenant's generated people, in memory. Nothing is sent anywhere.</summary>
public sealed class DemoChangeExecutor(DemoTenantDirectory directory, DemoUserRecords? records = null, Func<PasswordStyle>? passwordStyle = null)
    : IChangeExecutor
{
    PasswordStyle PasswordStyle => passwordStyle?.Invoke() ?? PasswordStyle.Default;

    public async Task<ApplyResult> ApplyAsync(ChangeOp change, CancellationToken cancellationToken = default)
    {
        // A person's own mailbox isn't a row in Groups: its delegates live with the records.
        if (change is SetMailboxAccess { Mailbox.Kind: "user" } own && records is not null)
        {
            await records.RememberDelegateAsync(own.Mailbox.Id, own.Person.Address ?? own.Person.Name, own.Right, own.New);
            return new ApplyResult(ChangeOutcome.Applied);
        }
        // What's inside a mailbox (rules, sharing, devices, deleted items) lives with the records.
        if (records is not null && change.Target.Kind == "user" && change is SetInboxRuleEnabled or RemoveInboxRule or SetFolderPermission or SetMobileDevice
                or RestoreDeletedItem)
        {
            var owner = (await directory.GetUsersAsync(cancellationToken)).FirstOrDefault(u => u.Id == change.Target.Id);
            var address = owner?.Mailbox?.PrimaryAddress ?? owner?.UserPrincipalName ?? "";
            records.ApplyContents(change, address);
            return new ApplyResult(ChangeOutcome.Applied);
        }
        if (change is CreateTemporaryAccessPass)
            return new ApplyResult(ChangeOutcome.Applied, "Pass them this code (demo).", Reveal: "Tap" + Random.Shared.Next(100000, 999999).ToString(System.Globalization.CultureInfo.InvariantCulture) + "!x");
        if (records is not null && change is SiteChange or ShareFiles && await records.ApplySiteAsync(change, cancellationToken) is { } site)
            return site;
        if (records is not null && records.ApplyRisk(change) is { } risk)
            return risk;
        if (records is not null && records.ApplyAuthMethods(change) is { } methods)
            return methods;
        if (records is not null && records.ApplyApp(change) is { } app)
            return app;
        if (records is not null && records.ApplyEDiscovery(change) is { } eDiscovery)
            return eDiscovery;
        if (records is not null && records.ApplyPurview(change) is { } purview)
            return purview;
        if (records is not null && records.ApplyOrg(change) is { } org)
            return org;
        if (records is not null && records.ApplyRetention(change) is { } retention)
            return retention;
        if (records is not null && records.ApplyCa(change))
            return new ApplyResult(ChangeOutcome.Applied);
        if (records is not null && await records.ApplyRoleAsync(change, cancellationToken))
            return new ApplyResult(ChangeOutcome.Applied);
        if (records is not null && records.ApplyDevice(change))
            return new ApplyResult(ChangeOutcome.Applied);
        // A device's own list of groups lives with the records; the group's members below.
        if (records is not null && change is SetGroupMembership { PersonType: "device" } joined)
            records.SetDeviceGroup(joined.Person.Id, joined.Group.Id, joined.Group.Name, joined.New);
        if (records is not null && records.ApplySecurity(change))
            return new ApplyResult(ChangeOutcome.Applied);
        if (records is not null && records.ApplyOneDrive(change) is { } oneDrive)
            return oneDrive;
        if (records is not null && records.ApplyMailSecurity(change) is { } mailSecurity)
            return mailSecurity;
        if (records is not null && records.ApplyMailDomain(change) is { } mailDomain)
            return mailDomain;
        if (records is not null && records.ApplySubmission(change) is { } submission)
            return submission;
        // Threat policies first: their settings are SetExchangeSetting too, with their own nouns.
        if (records is not null && records.ApplyThreatPolicy(change) is { } threat)
            return threat;
        if (records is not null && records.ApplyIntune(change) is { } intune)
            return intune;
        if (records is not null && records.ApplyPreset(change) is { } preset)
            return preset;
        if (records is not null && records.ApplyAlert(change) is { } alert)
            return alert;
        if (records is not null && records.ApplyExchangeOrg(change) is { } exchangeOrg)
            return exchangeOrg;
        if (change is CreateUser create)
            return await CreateUserAsync(create, cancellationToken);
        if (change is CreateGroup group)
        {
            var members = group.Members.Select(m => new GroupMember(m.Id, "user", group.Kind == GroupKind.SharedMailbox ? "Full access, Send as" : null)).ToArray();
            await directory.AddGroupAsync(new GroupSummary($"demo-g-{Guid.NewGuid():N}", group.Group.Name, group.Group.Address, group.Description, group.Kind,
                group.MembershipRule is not null, false, group.Kind == GroupKind.Microsoft365 ? (group.IsPrivate ? "Private" : "Public") : null, DateTimeOffset.UtcNow,
                members, group.Owners.Select(o => new GroupMember(o.Id, "user")).ToArray()));
            return new ApplyResult(ChangeOutcome.Applied);
        }
        if (await ApplyContactAsync(change, cancellationToken) is { } contacted)
            return contacted;
        if (records is not null && await records.ApplyLifecycleAsync(change, cancellationToken) is { } lifecycle)
            return lifecycle;
        if (await directory.ApplyGroupAsync(change, cancellationToken) is { } grouped)
            return grouped ? new ApplyResult(ChangeOutcome.Applied) : new ApplyResult(ChangeOutcome.Failed, "That group isn't in the demo any more.");
        if (change is ConvertMailbox convert)
            return Mailbox(convert.User.Id, m => m with { Type = convert.NewShared ? "Shared" : "User" })
                   ?? new ApplyResult(ChangeOutcome.Failed, "That person has no mailbox.");
        if (change is SetUserText text)
            records?.Remember(text.User.Id, text.Property, Empty(text.New));
        var result = change switch
        {
            SetUserText { Property: "displayName" } t => Done(directory.Update(t.User.Id, u => u with { DisplayName = t.New ?? u.DisplayName })),
            SetUserText { Property: "department" } t => Done(directory.Update(t.User.Id, u => u with { Department = Empty(t.New) })),
            SetUserText { Property: "jobTitle" } t => Done(directory.Update(t.User.Id, u => u with { JobTitle = Empty(t.New) })),
            SetUserText { Property: "userPrincipalName" } t => Done(directory.Update(t.User.Id, u => u with { UserPrincipalName = t.New ?? u.UserPrincipalName })),
            // Everything else on the Account tab lives only in the record details.
            SetUserText => Done(records is not null),
            SetSignInAllowed s => Done(directory.Update(s.User.Id, u => u with { AccountEnabled = s.New })),
            SetLicenseAssigned l when DemoUserRecords.SkuName(l.SkuId) is { } name =>
                Done(directory.Update(l.User.Id, u => u with
                {
                    Licenses = l.New ? u.Licenses.Append(name).Distinct().ToArray() : u.Licenses.Where(x => x != name).ToArray(),
                })),
            SetLicenseApps a => Remember(() => records?.RememberApps(a.User.Id, a.SkuId, a.NewDisabled)),
            RemoveAppAssignment r => Remember(() => records?.RememberRemovedApp(r.AssignmentId)),
            ResetPassword r => r.Chosen is null ? new ApplyResult(ChangeOutcome.Applied, Reveal: PasswordStyle.Create()) : new ApplyResult(ChangeOutcome.Applied, "Password set (demo)."),
            RevokeSessions => new ApplyResult(ChangeOutcome.Applied, "Signed out of every session (demo)."),
            SetManager m => Remember(() => records?.RememberManager(m.User.Id, m.NewId)),
            SetGroupMembership m => Done(directory.UpdateGroup(m.Group.Id, g => m.Role == GroupRole.Owner
                ? g with { Owners = Toggle(g.OwnerList, m.Person.Id, m.PersonType, null, m.New) }
                : g with { Members = Toggle(g.Members, m.Person.Id, m.PersonType, null, m.New) })),
            SetMailboxAccess a => Done(directory.UpdateGroup(a.Mailbox.Id, g => g with { Members = Grant(g.Members, a) })),
            SetMailAlias a => Mailbox(a.User.Id, m => m with
            {
                Aliases = a.New ? m.Aliases.Append(a.Address).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
                    : m.Aliases.Where(x => !string.Equals(x, a.Address, StringComparison.OrdinalIgnoreCase)).ToArray(),
            }),
            SetPrimaryAddress p => Mailbox(p.User.Id, m => m with
            {
                PrimaryAddress = p.New,
                Aliases = m.Aliases.Where(x => !string.Equals(x, p.New, StringComparison.OrdinalIgnoreCase)).Append(p.Old).ToArray(),
            }),
            SetForwarding f => Mailbox(f.User.Id, m => m with
            {
                ForwardingTo = f.NewTo,
                KeepsCopyWhenForwarding = f.NewTo is not null && f.NewKeepCopy,
                Forwarding = f.NewTo is null ? ForwardingKind.None : f.NewIsExternal ? ForwardingKind.External : ForwardingKind.Internal,
            }),
            SetHiddenFromAddressList h => Mailbox(h.User.Id, m => m with { HiddenFromAddressList = h.New }),
            SetAutoReply r => Remember(() =>
            {
                records?.RememberAutoReply(r.User.Id, r.New);
                directory.Update(r.User.Id, u => u.Mailbox is { } m ? u with { Mailbox = m with { AutoReply = r.New.State } } : u);
            }),
            SetMailboxValue v => await SettingsAsync(v.User.Id, s => v.Parameter switch
            {
                "RecipientLimits" => s with { RecipientLimit = v.New },
                "MaxSendSize" => s with { MaxSendBytes = MailDetails.ParseBytes(v.New) },
                "MaxReceiveSize" => s with { MaxReceiveBytes = MailDetails.ParseBytes(v.New) },
                "RequireSenderAuthenticationEnabled" => s with { OnlyInternalSenders = v.Value?.GetValue<bool>() == true },
                "RetentionPolicy" => s with { RetentionPolicy = v.New },
                "MessageCopyForSentAsEnabled" => s with { CopySentAs = v.Value?.GetValue<bool>() == true },
                "MessageCopyForSendOnBehalfEnabled" => s with { CopySentOnBehalf = v.Value?.GetValue<bool>() == true },
                "MailTip" => s with { MailTip = GroupMail.PlainTip(v.Value?.GetValue<string>()) },
                _ => s,
            }, cancellationToken),
            SetEmailApp a => await SettingsAsync(a.User.Id, s => s with { Apps = Switch(s.Apps, a.Parameter, a.New) }, cancellationToken,
                m => m with { Apps = Switch(m.Apps ?? new EmailApps(true, true, true, false, false, true, null, false), a.Parameter, a.New) }),
            SetArchive a => await SettingsAsync(a.User.Id, s => s with { ArchiveOn = a.New, AutoExpandingArchive = a.New && s.AutoExpandingArchive, ArchiveUsedBytes = a.New ? 0 : null },
                cancellationToken, m => m with { ArchiveEnabled = a.New }),
            EnableAutoExpandingArchive a => await SettingsAsync(a.User.Id, s => s with { AutoExpandingArchive = true }, cancellationToken),
            SetLitigationHold h => await SettingsAsync(h.User.Id, s => h.NewOn
                    ? s with { HoldOn = true, HoldDays = h.NewDays, HoldNote = h.NewNote, HoldSince = s.HoldOn ? s.HoldSince : DateTimeOffset.UtcNow, HoldBy = s.HoldBy ?? "you" }
                    : s with { HoldOn = false, HoldSince = null, HoldBy = null },
                cancellationToken, m => m with { LitigationHold = h.NewOn }),
            SetAllowedSender a => await SettingsAsync(a.User.Id, s => s with
            {
                AllowedSenders = a.New ? s.AllowedSenders.Append(a.Sender.Name).Distinct().ToArray()
                    : s.AllowedSenders.Where(x => !string.Equals(x, a.Sender.Name, StringComparison.OrdinalIgnoreCase)).ToArray(),
            }, cancellationToken),
            _ => null,
        };
        return result ?? new ApplyResult(ChangeOutcome.Failed, $"The demo can't apply \"{change.Label}\" changes.");
    }

    /// <summary>A new person in the demo: licensed ones get a mailbox, and they join their groups and get their manager.</summary>
    async Task<ApplyResult> CreateUserAsync(CreateUser create, CancellationToken cancellationToken)
    {
        if ((await directory.GetUsersAsync(cancellationToken)).Any(u => string.Equals(u.UserPrincipalName, create.User.Address, StringComparison.OrdinalIgnoreCase)))
            return new ApplyResult(ChangeOutcome.Failed, "Someone already has that sign-in name.");
        var id = $"demo-new-{Guid.NewGuid():N}";
        var upn = create.User.Address!;
        var licensed = create.Licenses.Count > 0;
        directory.AddUser(new UserSummary(id, create.User.Name, upn, licensed ? upn : null, create.Details.GetValueOrDefault("department"),
            create.Details.GetValueOrDefault("jobTitle"), create.SignInAllowed, UserKind.Member, DateTimeOffset.UtcNow, null,
            create.Licenses.Select(l => l.Name).ToArray(),
            licensed ? new MailboxInfo("User", upn, [], ForwardingKind.None, null, false, false, false, false, 0, 50L << 30, AutoReplyState.Off) : null,
            Activations: []));
        foreach (var group in create.Groups)
            directory.UpdateGroup(group.Group.Id, g => g with { Members = Toggle(g.Members, id, "user", null, true) });
        if (create.ManagerId is { } manager)
            records?.RememberManager(id, manager);
        return create.Chosen is null
            ? new ApplyResult(ChangeOutcome.Applied, Reveal: PasswordStyle.Create())
            : new ApplyResult(ChangeOutcome.Applied, "Created with the password you chose (demo).");
    }

    /// <summary>Mail contacts: made, changed, hidden or deleted (leaving every list); null for other changes.</summary>
    async Task<ApplyResult?> ApplyContactAsync(ChangeOp change, CancellationToken cancellationToken)
    {
        switch (change)
        {
            case CreateContact c:
            {
                var id = $"demo-c-{Guid.NewGuid():N}";
                directory.AddContact(new ContactSummary(id, c.Contact.Name, c.Contact.Address, Empty(c.FirstName), Empty(c.LastName), Empty(c.Company), Hidden: c.Hidden));
                foreach (var list in c.Lists)
                    directory.UpdateGroup(list.Group.Id, g => g with { Members = Toggle(g.Members, id, "orgContact", null, true) });
                return new ApplyResult(ChangeOutcome.Applied);
            }
            case SetContactText t:
                return Done(directory.UpdateContact(t.Contact.Id, x => t.Parameter switch
                {
                    "DisplayName" => x with { DisplayName = Empty(t.New) ?? x.DisplayName },
                    SetContactText.Address => x with { Email = Empty(t.New) ?? x.Email },
                    "FirstName" => x with { FirstName = Empty(t.New) },
                    "LastName" => x with { LastName = Empty(t.New) },
                    "Company" => x with { Company = Empty(t.New) },
                    "Department" => x with { Department = Empty(t.New) },
                    "Title" => x with { JobTitle = Empty(t.New) },
                    "Phone" => x with { Phone = Empty(t.New) },
                    "MobilePhone" => x with { Mobile = Empty(t.New) },
                    _ => x,
                }));
            case SetHiddenFromAddressList { User.Kind: ContactChange.Kind } h:
                return Done(directory.UpdateContact(h.User.Id, x => x with { Hidden = h.New }));
            case DeleteContact d:
                if (!directory.UpdateContact(d.Contact.Id, _ => null))
                    return null;
                foreach (var g in (await directory.GetGroupsAsync(cancellationToken)).Where(g => g.Members.Any(m => m.Id == d.Contact.Id)).ToArray())
                    directory.UpdateGroup(g.Id, x => x with { Members = Toggle(x.Members, d.Contact.Id, "orgContact", null, false) });
                return new ApplyResult(ChangeOutcome.Applied);
            default:
                return null;
        }
    }

    /// <summary>Changes the Mail tab's settings and, when given, the list's copy of the mailbox.</summary>
    async Task<ApplyResult?> SettingsAsync(string userId, Func<MailboxSettings, MailboxSettings> change, CancellationToken cancellationToken,
        Func<MailboxInfo, MailboxInfo>? listed = null)
    {
        var user = (await directory.GetUsersAsync(cancellationToken)).FirstOrDefault(u => u.Id == userId);
        if (records is null || user?.Mailbox is not { } mailbox)
            return null;
        records.RememberSettings(userId, mailbox, change);
        return listed is null ? new ApplyResult(ChangeOutcome.Applied) : Mailbox(userId, listed);
    }

    static EmailApps Switch(EmailApps apps, string parameter, bool on) => parameter switch
    {
        "OWAEnabled" => apps with { Owa = on },
        "MAPIEnabled" => apps with { Outlook = on },
        "ActiveSyncEnabled" => apps with { Mobile = on },
        "EwsEnabled" => apps with { Ews = on },
        "PopEnabled" => apps with { Pop = on },
        "ImapEnabled" => apps with { Imap = on },
        _ => apps with { SmtpSend = on },
    };

    ApplyResult? Mailbox(string userId, Func<MailboxInfo, MailboxInfo> change) =>
        Done(directory.Update(userId, u => u.Mailbox is { } m ? u with { Mailbox = change(m) } : u));

    static GroupMember[] Toggle(IReadOnlyList<GroupMember> list, string id, string type, string? access, bool present) =>
        present
            ? list.Any(m => m.Id == id) ? list.ToArray() : [.. list, new GroupMember(id, type, access)]
            : list.Where(m => m.Id != id).ToArray();

    /// <summary>A mailbox's people carry their rights as text ("Full access, Send as"): add or drop one.</summary>
    static GroupMember[] Grant(IReadOnlyList<GroupMember> people, SetMailboxAccess change)
    {
        var right = SetMailboxAccess.RightName(change.Right);
        var current = people.FirstOrDefault(p => p.Id == change.Person.Id);
        var rights = (current?.Access ?? "").Split(", ", StringSplitOptions.RemoveEmptyEntries).ToList();
        rights.Remove(right);
        if (change.New)
            rights.Add(right);
        var ordered = new[] { "Full access", "Send as", "Send on behalf" }.Where(rights.Contains).ToArray();
        var rest = people.Where(p => p.Id != change.Person.Id);
        return ordered.Length == 0
            ? rest.ToArray()
            : [.. rest, new GroupMember(change.Person.Id, "user", string.Join(", ", ordered))];
    }

    static ApplyResult? Done(bool applied) => applied ? new ApplyResult(ChangeOutcome.Applied) : null;

    ApplyResult? Remember(Action remember)
    {
        if (records is null)
            return null;
        remember();
        return new ApplyResult(ChangeOutcome.Applied);
    }

    static string? Empty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
