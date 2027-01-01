# TFVC's protocol

How Passenger speaks to a TFVC server (`src/Passenger.Tfvc`): Azure DevOps Services, and Azure DevOps Server 2019 Update
1 or newer. The window shows what a server workspace holds, off until Settings turns it on, and changes nothing yet, on
the disk or the server. Everything here is read from the sources of Microsoft's own client, Team
Explorer Everywhere (MIT, named in `THIRD_PARTY_NOTICES.md`), and from Microsoft's documentation. No real server has
been asked: the last part lists what that leaves unproven.

## Requests

A request is SOAP 1.2 over HTTP POST, `application/soap+xml; charset=utf-8`, with no action named: the server tells the
operation by the element in the body. Every version of the service writes its elements in one namespace,
`http://schemas.microsoft.com/TeamFoundation/2005/06/VersionControl/ClientServices/03`. Parameters are written in the
order `tests/Passenger.Tests/Tfvc/TfvcRequests.json` has them, a table `just tfvc-requests` writes from Microsoft's
service classes. Asked for the same, Passenger's requests say what that client's do: its sources, run by hand against
the tests' own server (`just tfvc-exchanges`), left theirs in `MicrosoftExchanges.xml`, and `TfvcRequestsTests` names
the few differences meant.

An answer is read as it comes, a row at a time, so a large one is never held whole. One that nests or goes on without
end is refused: 128 elements deep at most, 256 Ki characters of names, 16 MiB in one value, 1 MiB in a refusal, 512 MiB
in a list given back whole and 16 GiB in one handed on row by row.

| Service | Its path below the collection | Asked for |
|---|---|---|
| Location | `Services/v3.0/LocationService.asmx` | `Connect` |
| Repository 1.0 | named by `Connect` | `QueryHistory`, `QueryConflicts` |
| Repository 4.0 | named by `Connect` | `GetServerSettings`, `QueryWorkspaces`, `QueryWorkspace`, `QueryWorkspaceItems`, `QueryItems`, `QueryItemsExtended`, `QueryChangesetExtended`, `QueryChangesForChangeset` |
| Repository 5.0 | named by `Connect` | `QueryPendingSets`, `PendChanges`, `UndoPendingChanges`, `Get`, `UpdateLocalVersion`, `CheckIn` |
| Upload, download | named by `Connect` | a file's content |

`Connect` says who is signed in, the collection's id, and where each service is. A service's address is worked out from
the address the person gave first, then from the one the server prefers, as a server behind a public address names
itself by one of its own network's. A server that names no `ISCCProvider5.2` is too old and is refused.

A path on this machine is sent as it is on Windows, and as `U:\folder\file` on Linux and macOS, which have no drives. A
computer's name is cut to its first 31 characters.

**Uploads** are a form of the fields `item`, `wsname`, `wsowner`, `filelength`, `hash` and `range`, then the bytes, 4
MiB at a time. A file of up to 16 MiB is packed by gzip where that makes it smaller. **Downloads** go to the address a
row gives, its text unchanged but for characters an address can't hold. Each is held to the MD5 the server gave for it.
One that breaks off partway, or whose packing ends early, is brought again from its beginning, three times at most; one
that came whole and is damaged is refused at once. An address with `fid=1023` stands for content destroyed at the
server, and is not asked for.

**A Get** asks for 250,000 operations at once, as Microsoft's client does, and says whether there may be more: they come
with another, once the server was told of the first. One that asks for everything again has no limit, as the server
would give its first part each time.

## Signing in

A **personal access token** goes as Basic, with the first request. An **account** (a name and a password, or the one
signed in to Windows) goes only by Negotiate or NTLM, never as Basic.

- **A refused sign-in is sent once.** A domain counts each wrong password toward locking the account out. While the
  server has not yet taken a sign-in, one request goes at a time; the others wait and learn what became of it. A refusal
  is kept, in memory and in a file that every Passenger on the machine reads under a lock, until the person changes the
  sign-in or asks for it to be tried again. The file holds hashes and moments, no name and no password. A refused token
  is refused for its collection, a refused account for its whole server. But where the server took the account from
  other collections this session and not from this one, counted since it last refused it as a whole, it is refused for
  this one alone, where it may only have no access. Trying again doesn't change that.
- **A sign-in begun is seen to its end.** Giving up a request that carries one, or closing its connection, leaves it up
  to 30 seconds more, so that what became of the password is known. One whose answer is lost is not sent again by
  itself, and those that waited for it fail with it, in every Passenger on the machine: a second file beside the first
  tells the others of it. After that it goes again only once the person asks for it.
- **A sign-in goes only where it belongs.** An account goes to the collection's own host alone. A token also goes to a
  host the collection's location service names, over https. No redirect is followed.
- **Over plain http**, a token is refused, and an account goes only once the person agreed to it for that server. This
  machine's own addresses are let through.
- **A folder not trusted** asks a server nothing.
- A server refuses a sign-in by `401`, by sending on to its sign-in page, or by answering with that page. A page without
  the server's own headers is a proxy's or a network's, and does not count as a refusal.

What this does not prevent:

- Where a machine reaches a Kerberos realm, a wrong password may count once there before NTLM tries it.
- A password changed on the domain while Passenger runs may be refused on several connections at once, and once more by
  each collection first opened then. A request given up before its refusal came leaves nothing known, so the next sends
  the old password once more. Windows does not count a password that was one of the last two.
- A refusal that comes late, of a request sent before the server took the sign-in again, is passed over within one
  Passenger. What another Passenger was taken for it doesn't know, so there a right sign-in is then told as refused, in
  both, until the person tries again.
- A Passenger that ends while a sign-in is still unanswered leaves nothing known of it, so the next start sends it
  again.
- On Linux, NTLM by a name and a password needs the system's `gss-ntlmssp`.

## Limits and lost answers

`Retry-After` is kept on every answer, one that succeeds too. The next request waits it out, unless it is longer than
five minutes: then it fails, saying how long. A `429` that names no time is waited out by a guess, from 2 seconds up,
which is never told as the server's word. A question answered `429` is asked again, sent five times in all at most.
A change answered `429` is not, as whoever asked for it may not want it any more.

A question whose connection breaks before its answer begins is asked once more, unless it went with an account's
password; one given up after 30 minutes of silence is not. Nor is one whose answer breaks off partway, as its rows may
have been handed on. **A change is never sent twice**: its failure says that it may have been made
(`TfvcFailure.MayHaveRun`), and whoever asked finds out by looking. This holds for an answer that broke off, never came,
came from a gateway or could not be read. It does not hold for a refusal by the server itself, nor for a request that
never left. A change given up while it is under way may have been made too, which nothing says: whoever gives one up
looks as well.

For a file, .NET asks again by itself, up to three times, where the connection is closed before an answer begins, kept
or new. With the one repeat above that is up to eight requests each time a file is brought. A file asked for with an
account goes with an empty body, which keeps .NET from it: each of its repeats would send the password anew.

## What no real server has confirmed

The tests ask a server of their own (`StandInTfvc`), written from Microsoft's client's sources apart from Passenger's
client, so one misreading can't hide in both. Microsoft's client itself, compiled from those sources, has worked against
it (`MicrosoftClientTests`): it read every answer and did what it was asked. That client's own sign-ins, conflicts
settled, shelvesets, branches and workspaces made are not among what it did there. None of this shows what the sources
leave open or have wrong.

**Settled by:** R, a run that only reads from a real server; W, a run in a workspace made for it; S, a server or a
machine set up for it. The tests are `TfvcServerTests`' unless another class is named.

| Passenger relies on | If it is wrong | Test | Settled by |
|---|---|---|---|
| Servers still offer the versions of `Repository.asmx` asked here (1.0, 4.0 and 5.0) over SOAP 1.2 | Nothing works | `A_file_is_brought_changed_and_checked_in_on_either_kind_of_server` | R |
| The location service answers at `Services/v3.0`, on `dev.azure.com` too, and names the upload and download addresses | No connection | the same; `TfvcAddressesTests` | R |
| `ISCCProvider5.2` is named by every server from 2019 Update 1 on. 2013 and 2015 name it too, so they are let in unsupported | A good server is refused | `TfvcAddressesTests` | R |
| Moments are written as XML writes them, whatever the server's own language | Rows are refused as unreadable | `SoapReaderTests` | R |
| A refusal's name and details, in `detail` or `soap:Detail` | The wrong words; a gated check-in is not told from a failure | `A_refusal_comes_with_its_name_and_what_the_server_says_beside`; `SoapReaderTests` | R, S |
| Answers are valid XML, whatever a comment holds | Some changesets can't be listed | `SoapReaderTests` | R |
| A token with Code (full) alone is enough for SOAP | People need a token for everything | none: the stand-in knows no scopes | R |
| How a server answers without a sign-in, and that its sign-in page carries `X-TFS-` headers | A refusal is told as a page in the way, or a page as a refusal | `A_refusal_of_the_sign_in_is_known_however_the_server_answers_it` | R |
| A token refused by another host its collection names says nothing of the collection | A good token is taken for refused, or a refused one is sent again | none: the stand-in has no address over https | S |
| Negotiate and NTLM work through .NET off Windows too | No Windows sign-in there | `An_account_signs_in_and_a_wrong_one_costs_one_logon`, by .NET's own NTLM, not the system's | S |
| `Retry-After` and `429` come on SOAP answers and downloads | Passenger slows down only once it is blocked | `A_server_asking_to_be_left_alone_is` | R |
| A computer's name is cut to 31 characters and is what .NET calls the machine | A person's workspaces aren't found | none: only a server's own list tells | R |
| Visual Studio 2022 and later, and Microsoft's client, list this computer's workspaces in `VersionControl.config`, each in a version's own `Cache` folder, in the form Microsoft's client writes | A workspace isn't found until its server lists it, after a sign-in | `KnownWorkspacesTests`, over files written from that client's sources | R |
| Every item a workspace holds comes with the changeset it is held at (`cs`) | Bars and diffs against the wrong version | `WorkspaceViewTests` | R |
| A pending undelete or merge names the version it began from | Such a file shows no bars | `WorkspaceViewTests` | W |
| A file's history asked for by its name at a version follows it back through its renames | History ends at the last rename | `A_files_history_is_told_by_the_page_through_its_renames_and_each_version_opens` (`WorkspaceViewTests`) | R |
| `U:\folder\file` is how a path of Linux or macOS travels | Nothing works there | `A_file_is_brought_changed_and_checked_in_on_either_kind_of_server`, off Windows | W |
| One `PendChanges` answer has an entry for each change, and passes over a refused item without failing the rest | Wrong marks on files | `A_refusal_comes_with_its_name_and_what_the_server_says_beside` | W |
| A change to a file somebody else is changing is made, with a warning beside it | A warning is told as a refusal, or a refusal as a warning | `Others_work_on_a_file_is_told_beside_a_change_to_it_and_as_a_conflict_once_they_check_it_in` | W |
| A conflict says what was done on the server (`bchg`, `tctyp`), and gives the hash of the version both came from and of the server's | The wrong ways out of a conflict are offered | the same | W |
| "Force check-out local version" keeps a server from bringing the newest version at a check-out | A file changes under the person's typing | none yet | S |
| The changes pending on an item are found by the name a rename took from it too (`QueryPendingSets`) | A file renamed in Visual Studio in the same moment as Passenger takes it to an older version has to be got again | `What_another_client_has_checked_out_keeps_its_version_and_its_text` (`LandingCheckoutsTests`) | W |
| A pending change says where its file is here and the version it was made on (`local`, `ver`) also once the item was told to be nowhere here | The same: the file has to be got again. One whose place isn't said is given back where it was, unless it was renamed | the same, and `What_could_not_be_given_back_is_by_the_next_operation` (`LandingCheckoutsTests`) | W |
| An item keeps its number (`itemid`) through a rename. Servers since TFS 2010 may instead give the new name a number of its own | A file another client renamed in the midst of a landing isn't known for the same one, and has to be got again | `What_got_a_name_a_landing_left_knows_nothing_of_is_who_brought_its` (`LandingCheckoutsTests`) | W |
| `UpdateLocalVersion` is what ends a Get: what isn't told of is brought again | Files missing after a crash | `A_file_is_brought_changed_and_checked_in_on_either_kind_of_server` | W |
| A Get gives no more than it is asked for, and the rest once it is told of the first part | Files missing from a very large project | `What_is_more_than_a_server_gives_at_once_is_told_to_be_and_comes_in_parts` | W |
| A file asked for with `Full` recursion stands for every file of its name in its folder and below, as Microsoft's client takes it | More files are brought or undone than were asked for | `What_a_client_is_told_is_as_microsofts_client_has_it` in `StandInTfvcTests`; Passenger's own requests for one file ask for `None` | R |
| A download address stays good through a long Get | Late files fail and are asked for again | none: the stand-in's never end | W |
| A file has an MD5 of its unpacked content; a server in FIPS mode may send none, and then nothing is checked | Files refused, or damage unseen | `A_file_whose_answer_breaks_off_is_brought_again_and_one_that_differs_is_refused` | R, S |
| An upload's form: its fields' order, the file name `item`, the line break after `range`, `bytes=0--1/0` for an empty file | Check-ins fail | `A_changed_files_content_reaches_the_server_whole_whatever_its_size` | W |
| A part sent again after a lost answer does no harm | A large upload has to begin again | none: a server's own store tells | W |
| `changePendedFlags` says that the workspace's own folders changed as something was pended or undone | Files land in the wrong folder until the workspace is asked for again | `An_answer_that_leaves_out_what_became_of_a_change_is_not_taken_for_one_that_tells` | W |
| `CheckInResult` always says its changeset, 0 where none was made | A check-in that was made is told as one that may have been | the same | W |
| A check-in is all or nothing | Half a change is checked in | `Others_work_on_a_file_is_told_beside_a_change_to_it_and_as_a_conflict_once_they_check_it_in` | W |
