import com.microsoft.tfs.core.TFSConnection;
import com.microsoft.tfs.core.TFSTeamProjectCollection;
import com.microsoft.tfs.core.clients.framework.internal.ServiceInterfaceIdentifiers;
import com.microsoft.tfs.core.clients.framework.internal.ServiceInterfaceNames;
import com.microsoft.tfs.core.clients.versioncontrol.GetItemsOptions;
import com.microsoft.tfs.core.clients.versioncontrol.GetOptions;
import com.microsoft.tfs.core.clients.versioncontrol.GetStatus;
import com.microsoft.tfs.core.clients.versioncontrol.PendChangesOptions;
import com.microsoft.tfs.core.clients.versioncontrol.VersionControlClient;
import com.microsoft.tfs.core.clients.versioncontrol.WorkspaceLocation;
import com.microsoft.tfs.core.clients.versioncontrol.Workstation;
import com.microsoft.tfs.core.clients.versioncontrol.exceptions.CheckinException;
import com.microsoft.tfs.core.clients.versioncontrol.exceptions.VersionControlException;
import com.microsoft.tfs.core.clients.versioncontrol.soapextensions.Change;
import com.microsoft.tfs.core.clients.versioncontrol.soapextensions.Changeset;
import com.microsoft.tfs.core.clients.versioncontrol.soapextensions.CheckinNote;
import com.microsoft.tfs.core.clients.versioncontrol.soapextensions.CheckinNoteFieldValue;
import com.microsoft.tfs.core.clients.versioncontrol.soapextensions.Conflict;
import com.microsoft.tfs.core.clients.versioncontrol.soapextensions.DeletedState;
import com.microsoft.tfs.core.clients.versioncontrol.soapextensions.ExtendedItem;
import com.microsoft.tfs.core.clients.versioncontrol.soapextensions.Item;
import com.microsoft.tfs.core.clients.versioncontrol.soapextensions.ItemType;
import com.microsoft.tfs.core.clients.versioncontrol.soapextensions.LockLevel;
import com.microsoft.tfs.core.clients.versioncontrol.soapextensions.PendingChange;
import com.microsoft.tfs.core.clients.versioncontrol.soapextensions.PendingSet;
import com.microsoft.tfs.core.clients.versioncontrol.soapextensions.PolicyFailureInfo;
import com.microsoft.tfs.core.clients.versioncontrol.soapextensions.PolicyOverrideInfo;
import com.microsoft.tfs.core.clients.versioncontrol.soapextensions.RecursionType;
import com.microsoft.tfs.core.clients.versioncontrol.soapextensions.ServerSettings;
import com.microsoft.tfs.core.clients.versioncontrol.soapextensions.Workspace;
import com.microsoft.tfs.core.clients.versioncontrol.soapextensions.WorkspaceItem;
import com.microsoft.tfs.core.clients.versioncontrol.specs.DownloadSpec;
import com.microsoft.tfs.core.clients.versioncontrol.specs.ItemSpec;
import com.microsoft.tfs.core.clients.versioncontrol.specs.version.ChangesetVersionSpec;
import com.microsoft.tfs.core.clients.versioncontrol.specs.version.LatestVersionSpec;
import com.microsoft.tfs.core.config.ConnectionInstanceData;
import com.microsoft.tfs.core.config.DefaultConnectionAdvisor;
import com.microsoft.tfs.core.config.client.ClientFactory;
import com.microsoft.tfs.core.config.client.DefaultClientFactory;
import com.microsoft.tfs.core.httpclient.UsernamePasswordCredentials;

import java.io.ByteArrayOutputStream;
import java.io.IOException;
import java.io.OutputStream;
import java.lang.reflect.Constructor;
import java.net.HttpURLConnection;
import java.net.Proxy;
import java.net.URI;
import java.net.URL;
import java.nio.charset.StandardCharsets;
import java.nio.file.Files;
import java.nio.file.Path;
import java.nio.file.Paths;
import java.nio.file.StandardCopyOption;
import java.security.MessageDigest;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.Collections;
import java.util.Iterator;
import java.util.List;
import java.util.Locale;
import java.util.TimeZone;
import java.util.concurrent.atomic.AtomicBoolean;

import ms.tfs.versioncontrol.clientservices._03._Repository4Soap;
import ms.tfs.versioncontrol.clientservices._03._Repository5Soap;
import ms.tfs.versioncontrol.clientservices._03._RepositoryExtensionsSoap;
import ms.tfs.versioncontrol.clientservices._03._RepositorySoap;

/**
 * Microsoft's own TFVC client, Team Explorer Everywhere (TEE), put to work against the tests' stand-in server, which
 * keeps what it was asked. Before each call it tells the test what the call is for and which of TEE's methods it goes
 * through. After each it holds what TEE read to what the server has, as MicrosoftExchanges.cs sets it up, and ends with 1
 * where TEE read something else, or failed.
 */
public final class MicrosoftClient {
    private static final String[] NO_FILTERS = null;

    private static URL told;
    private static Path work;
    private static Path written;
    private static int wrong;

    private MicrosoftClient() {
    }

    /**
     * Takes the address of the server, that of a second one which packs what it sends, the address that is told of each
     * call, the folder the workspace maps, and the folder of what the user is to have written.
     */
    public static void main(final String[] args) throws Exception {
        told = new URL(args[2]);
        work = Paths.get(args[3]);
        written = Paths.get(args[4]);
        withTheServer(new URI(args[0]));
        withTheServerThatPacks(new URI(args[1]));
        System.out.println(wrong == 0 ? "TEE read all of it as the server has it" : wrong + " things went wrong");
        System.exit(wrong == 0 ? 0 : 1);
    }

    private static void withTheServer(final URI address) throws Exception {
        final TFSTeamProjectCollection collection = connect(address);
        final VersionControlClient[] made = new VersionControlClient[1];
        call("connects: finds the services and who is signed in", "TFSTeamProjectCollection.getVersionControlClient", () -> {
            made[0] = collection.getVersionControlClient();
            expect("the user", names(collection.getAuthorizedIdentity().getUniqueName(), collection.getAuthorizedIdentity().getDisplayName()), "CORP\\anna", "Anna Lind");
        });
        final VersionControlClient client = made[0];
        final List<String> failures = new ArrayList<>();
        client.getEventEngine().addNonFatalErrorListener(
            event -> failures.add(event.getFailure() != null ? event.getFailure().getCode() : String.valueOf(event.getThrowable())));
        call("asks for a service it wasn't told of", "LocationService.locationForCurrentConnection",
            () -> expect("a service there isn't", names(collection.getServerDataProvider().locationForCurrentConnection(
                ServiceInterfaceNames.VERSION_CONTROL_ADMIN, ServiceInterfaceIdentifiers.VERSION_CONTROL_ADMIN)), "null"));
        final Workspace workspace = askAboutTheServer(client);
        getAndMeetAConflict(client, workspace);
        changeAndCheckIn(client, workspace, failures);
        readHistory(client);
        fail(client, workspace, failures);
        expect("failures nobody caused", failures);
        collection.close();
    }

    private static Workspace askAboutTheServer(final VersionControlClient client) throws Exception {
        call("asks for the server's settings", "VersionControlClient.getServerSettingsWithFallback", () -> {
            final AtomicBoolean isFallback = new AtomicBoolean();
            final ServerSettings settings = client.getServerSettingsWithFallback(isFallback);
            expect("the settings", names(settings.getMaxAllowedServerPathLength(), settings.getDefaultWorkspaceLocation() == WorkspaceLocation.SERVER, isFallback), "399", "true", "false");
        });
        call("asks for the newest changeset's number", "VersionControlClient.getLatestChangesetID",
            () -> expect("the newest changeset", names(client.getLatestChangesetID()), "263"));
        call("asks for the user's workspaces on this computer", "VersionControlClient.queryWorkspaces", () -> {
            final List<String> read = new ArrayList<>();
            for (final Workspace found : client.queryWorkspaces(null, ".", "ANNAS-PC")) {
                read.add(found.getName() + " " + found.getOwnerName() + " " + found.getComputer() + " " + found.getFolders()[0].getServerItem() + " " + found.getFolders()[0].getLocalItem());
            }
            expect("the workspaces", read, "Laptop CORP\\anna ANNAS-PC $/Passenger " + work);
        });
        call("asks for them again, for what TEE keeps of them on this computer", "Workstation.updateWorkspaceInfoCache",
            () -> Workstation.getCurrent(client.getConnection().getPersistenceStoreProvider()).updateWorkspaceInfoCache(client, "."));
        final Workspace[] asked = new Workspace[1];
        call("asks for one workspace by its name", "VersionControlClient.queryWorkspace", () -> {
            asked[0] = client.queryWorkspace("Laptop", ".");
            expect("the workspace", names(asked[0].getName(), asked[0].getLocation() == WorkspaceLocation.SERVER, asked[0].isLocal()), "Laptop", "true", "true");
        });
        final Workspace workspace = asked[0];
        call("asks for every item as it is now", "VersionControlClient.getItems",
            () -> expect("the items", items(client.getItems("$/Passenger", RecursionType.FULL).getItems()),
                "2 $/Passenger folder -3 0", "2 $/Passenger/docs folder -3 0", "2 $/Passenger/docs/empty.txt file 65001 0", "2 $/Passenger/docs/Größe & mehr.txt file 1252 5",
                "263 $/Passenger/log.txt file 65001 8", "2 $/Passenger/src folder -3 0", "2 $/Passenger/src/logo.bin file -1 4", "3 $/Passenger/src/Program.cs file 65001 5"));
        call("asks for every item as a changeset left it", "VersionControlClient.getItems",
            () -> expect("the items of 2", items(client.getItems("$/Passenger", new ChangesetVersionSpec(2), RecursionType.FULL).getItems()),
                "2 $/Passenger folder -3 0", "2 $/Passenger/docs folder -3 0", "2 $/Passenger/docs/empty.txt file 65001 0", "2 $/Passenger/docs/Größe & mehr.txt file 1252 5",
                "2 $/Passenger/old.txt file 65001 3", "2 $/Passenger/src folder -3 0", "2 $/Passenger/src/logo.bin file -1 4", "2 $/Passenger/src/Program.cs file 65001 5"));
        call("asks what others do to a folder's files", "Workspace.getExtendedItems", () -> {
            final List<String> read = new ArrayList<>();
            for (final ExtendedItem item : workspace.getExtendedItems("$/Passenger/src/*", DeletedState.NON_DELETED, ItemType.ANY)) {
                read.add(item.getLatestVersion() + " " + item.getSourceServerItem() + " " + item.getLocalVersion() + " " + item.getLockLevel().toUIString() + " " + item.getLockOwner() + " " + item.hasOtherPendingChange());
            }
            expect("the extended items", read, "2 $/Passenger/src/logo.bin 0 check-in CORP\\ben true", "3 $/Passenger/src/Program.cs 0 none null false");
        });
        return workspace;
    }

    private static void getAndMeetAConflict(final VersionControlClient client, final Workspace workspace) throws Exception {
        final String program = local("src/Program.cs");
        call("gets every file as a changeset left it, each downloaded, then says what it has", "Workspace.get", () -> {
            expect("the get of 2", status(workspace.get(new ChangesetVersionSpec(2), GetOptions.NONE)), "8 8 0 0");
            expect("the files of 2", names(hash(program), hash(local("docs/Größe & mehr.txt")), Files.size(work.resolve("docs/empty.txt"))),
                hash("one\r\n".getBytes(StandardCharsets.UTF_8)), hash("Größe".getBytes("windows-1252")), "0");
        });
        call("asks what the workspace has", "Workspace.getItems", () -> {
            final List<String> read = new ArrayList<>();
            for (final WorkspaceItem item : workspace.getItems(specs("$/Passenger/src", RecursionType.FULL), DeletedState.NON_DELETED, ItemType.FILE, true, GetItemsOptions.NONE)[0].getItems()) {
                read.add(item.getChangeSetID() + " " + item.getServerItem() + " " + item.getLocalItem() + " " + (item.getDownloadURL() != null));
            }
            expect("the workspace's items", read, "2 $/Passenger/src/logo.bin " + local("src/logo.bin") + " true", "2 $/Passenger/src/Program.cs " + program + " true");
        });
        call("checks a file out without a lock", "Workspace.pendEdit",
            () -> expect("the check-out", names(workspace.pendEdit(paths(program), RecursionType.NONE, LockLevel.UNCHANGED, null, GetOptions.NONE, PendChangesOptions.NONE)), "1"));
        write("src/Program.cs");
        call("gets the newest of everything, one file of it changed on both sides, which TEE tries to merge", "Workspace.get",
            () -> expect("the get of the newest", status(workspace.get(LatestVersionSpec.INSTANCE, GetOptions.NONE)), "3 2 0 1"));
        call("asks for the conflicts", "Workspace.queryConflicts", () -> {
            final List<String> read = new ArrayList<>();
            for (final Conflict conflict : workspace.queryConflicts(null)) {
                read.add(conflict.getYourServerItem() + " " + conflict.getBaseVersion() + " " + conflict.getYourVersion() + " " + conflict.getTheirVersion() + " " + conflict.getType().getValue() + " "
                    + conflict.isResolved() + " " + conflict.getTargetLocalItem() + " " + hex(conflict.getTheirHashValue()));
            }
            expect("the conflicts", read, "$/Passenger/src/Program.cs 2 2 3 1 false " + program + " " + hash("two\r\n".getBytes(StandardCharsets.UTF_8)));
        });
        call("checks the conflicting file in, which is refused", "Workspace.checkIn", () -> {
            try {
                expect("a conflicting check-in", names(workspace.checkIn(workspace.getPendingChanges().getPendingChanges(), "too early")), "refused");
            } catch (final CheckinException refused) {
                expect("the check-in's conflict", names(refused.getCheckinConflicts().length, refused.isAnyResolvable(), refused.allConflictsResolved()), "1", "true", "false");
            }
        });
        call("undoes the change, whose file comes back", "Workspace.undo", () -> {
            expect("the undo", names(workspace.undo(specs("$/Passenger/src/Program.cs", RecursionType.NONE))), "1");
            expect("the file undone", names(hash(program)), hash("one\r\n".getBytes(StandardCharsets.UTF_8)));
        });
        call("gets what is newer still", "Workspace.get", () -> {
            expect("the last get", status(workspace.get(LatestVersionSpec.INSTANCE, GetOptions.NONE)), "1 1 0 0");
            expect("the newest file", names(hash(program)), hash("two\r\n".getBytes(StandardCharsets.UTF_8)));
        });
    }

    private static void changeAndCheckIn(final VersionControlClient client, final Workspace workspace, final List<String> failures) throws Exception {
        call("checks a file out with a check-out lock", "Workspace.pendEdit",
            () -> expect("the locked check-out", names(workspace.pendEdit(paths(local("src/Program.cs")), RecursionType.NONE, LockLevel.CHECKOUT, null, GetOptions.NONE, PendChangesOptions.NONE)), "1"));
        write("src/Program.cs");
        write("src/Names.cs");
        write("docs/nothing.txt");
        write("data/large.bin");
        call("adds files, one of them empty and one over 4 MiB", "Workspace.pendAdd", () -> expect("the adds",
            names(workspace.pendAdd(paths(local("src/Names.cs"), local("docs/nothing.txt"), local("data/large.bin")), false, null, LockLevel.UNCHANGED, GetOptions.NONE, PendChangesOptions.NONE)), "3"));
        call("deletes a file", "Workspace.pendDelete", () -> {
            expect("the deletion", names(workspace.pendDelete(paths(local("docs/empty.txt")), RecursionType.NONE, LockLevel.UNCHANGED, GetOptions.NONE, PendChangesOptions.NONE)), "1");
            expect("the deleted file", names(Files.exists(work.resolve("docs/empty.txt"))), "false");
        });
        call("renames a file", "Workspace.pendRename", () -> {
            expect("the rename", names(workspace.pendRename(local("docs/Größe & mehr.txt"), local("docs/Maße.txt"), LockLevel.UNCHANGED, GetOptions.NONE, false, PendChangesOptions.NONE)), "1");
            expect("the renamed file", names(Files.exists(work.resolve("docs/Maße.txt"))), "true");
        });
        final PendingChange[][] pending = new PendingChange[1][];
        call("asks for the workspace's pending changes", "Workspace.getPendingChanges", () -> {
            pending[0] = workspace.getPendingChanges().getPendingChanges();
            expect("the pending changes", pending(pending[0]), "add $/Passenger/data/large.bin", "add $/Passenger/docs/nothing.txt", "add $/Passenger/src/Names.cs",
                "delete $/Passenger/docs/empty.txt", "lock, edit $/Passenger/src/Program.cs", "rename $/Passenger/docs/Maße.txt");
        });
        call("asks for everybody's pending changes", "VersionControlClient.queryPendingSets", () -> {
            final List<String> read = new ArrayList<>();
            for (final PendingSet set : client.queryPendingSets(paths("$/Passenger"), RecursionType.FULL, false, null, null)) {
                read.add(set.getName() + " " + set.getOwnerName() + " " + set.getComputer() + " " + set.getPendingChanges().length);
            }
            expect("everybody's changes", read, "Laptop CORP\\anna ANNAS-PC 6", "Office CORP\\ben BENS-PC 1");
        });
        call("checks everything in: each file uploaded, the large one in parts, then the changes", "Workspace.checkIn", () -> {
            final CheckinNote note = new CheckinNote(new CheckinNoteFieldValue[] {new CheckinNoteFieldValue("Reviewer", "Ben & Co")});
            final PolicyOverrideInfo override = new PolicyOverrideInfo("late", new PolicyFailureInfo[] {new PolicyFailureInfo("Build", "no build ran")});
            // The method that takes no author loses the policies overridden.
            expect("the check-in", names(workspace.checkIn(pending[0], null, null, "Größer & <besser>\nin two lines", note, null, override)), "264");
        });
        expect("failures of the changes", failures);
    }

    private static void readHistory(final VersionControlClient client) throws Exception {
        call("asks for a changeset with its changes", "VersionControlClient.getChangeset", () -> {
            final Changeset changeset = client.getChangeset(264);
            expect("the changeset", names(changeset.getOwner(), changeset.getComment(), changeset.getCheckinNote().getValues()[0].getValue(), changeset.getPolicyOverride().getComment(),
                changeset.getPolicyOverride().getPolicyFailures().length), "CORP\\anna", "Größer & <besser>\nin two lines", "Ben & Co", "late", "1");
            expect("the changeset's changes", changes(changeset.getChanges()), "add $/Passenger/data", "add $/Passenger/data/large.bin",
                "add $/Passenger/docs/nothing.txt", "add $/Passenger/src/Names.cs", "delete $/Passenger/docs/empty.txt", "edit $/Passenger/src/Program.cs", "rename $/Passenger/docs/Maße.txt");
        });
        call("asks for a changeset's changes three at a time", "VersionControlClient.getChangesForChangeset", () -> {
            final List<Change> read = new ArrayList<>();
            ItemSpec last = null;
            for (Change[] page = page(client, last); page.length > 0; page = page(client, last)) {
                read.addAll(Arrays.asList(page));
                last = new ItemSpec(page[page.length - 1].getItem().getServerItem(), RecursionType.NONE);
            }
            expect("the changes in pages", names(read.size()), "7");
        });
        call("asks for a file's history", "VersionControlClient.queryHistory", () -> {
            final List<String> read = new ArrayList<>();
            for (final Changeset changeset : client.queryHistory("$/Passenger/src/Program.cs", LatestVersionSpec.INSTANCE, 0, RecursionType.NONE, null, null, null, 256, true, false, true, false)) {
                read.add(changeset.getChangesetID() + " " + changeset.getOwner() + " " + changeset.getComment() + " " + changeset.getDate().getTime().toInstant() + " " + changes(changeset.getChanges()));
            }
            expect("the history", read, "264 CORP\\anna Größer & <besser>\nin two lines 2020-01-12T00:00:00Z [edit $/Passenger/src/Program.cs]",
                "3 CORP\\ben two 2020-01-01T03:00:00Z [edit $/Passenger/src/Program.cs]", "2 CORP\\ben one 2020-01-01T02:00:00Z [add $/Passenger/src/Program.cs]");
        });
        call("asks for a history longer than a page", "VersionControlClient.queryHistoryIterator", () -> {
            final Iterator<Changeset> history = client.queryHistoryIterator("$/Passenger/log.txt", LatestVersionSpec.INSTANCE, 0, RecursionType.NONE, null, null, null, Integer.MAX_VALUE, true, false, false, false);
            int count = 0;
            int next = 263;
            for (; history.hasNext(); count++, next--) {
                final int read = history.next().getChangesetID();
                if (read != next) {
                    expect("the history in pages", names(read), String.valueOf(next));
                    return;
                }
            }
            expect("the whole history", names(count), "260");
        });
        call("asks for one file with its address, and downloads it", "VersionControlClient.getItem, downloadFileToStream", () -> download(client, "$/Passenger/src/Names.cs", written.resolve("src/Names.cs")));
    }

    private static void fail(final VersionControlClient client, final Workspace workspace, final List<String> failures) throws Exception {
        call("asks for a workspace there isn't, a fault", "VersionControlClient.queryWorkspace", () -> {
            try {
                expect("a workspace there isn't", names(client.queryWorkspace("Nowhere", ".")), "refused");
            } catch (final VersionControlException refused) {
                expect("the fault", names(refused.getClass().getSimpleName()), "WorkspaceNotFoundException");
            }
        });
        call("checks out a file there isn't, a failure beside no fault", "Workspace.pendEdit", () -> {
            expect("a check-out of nothing", names(workspace.pendEdit(paths("$/Passenger/none.cs"), RecursionType.NONE, LockLevel.UNCHANGED, null, GetOptions.NONE, PendChangesOptions.NONE)), "0");
            expect("the failure", failures, "ItemNotFoundException");
            failures.clear();
        });
        call("downloads a file whose content was destroyed, an error in a header", "VersionControlClient.getItem, downloadFileToStream", () -> {
            final Item gone = client.getItem("$/Shared/gone.txt", LatestVersionSpec.INSTANCE, DeletedState.NON_DELETED, true);
            try {
                client.downloadFileToStream(new DownloadSpec(gone.getDownloadURL()), new ByteArrayOutputStream(), true);
                expect("a destroyed file", names("downloaded"), "refused");
            } catch (final VersionControlException | NullPointerException refused) {
                // TEE lets go of the answer before it reads the error's words, and then misses them.
                expect("the download's error", names(refused.getStackTrace()[0].getMethodName()), "handleStatus");
            }
        });
    }

    private static void withTheServerThatPacks(final URI address) throws Exception {
        final TFSTeamProjectCollection collection = connect(address);
        final VersionControlClient[] made = new VersionControlClient[1];
        call("connects to a hosted server, whose answers come packed and in chunks", "TFSTeamProjectCollection.getVersionControlClient", () -> made[0] = collection.getVersionControlClient());
        call("asks for one file with its address, and downloads it, which comes packed", "VersionControlClient.getItem, downloadFileToStream",
            () -> download(made[0], "$/Passenger/src/Names.cs", written.resolve("src/Names.cs")));
        collection.close();
    }

    private static TFSTeamProjectCollection connect(final URI address) {
        return new TFSTeamProjectCollection(address, new UsernamePasswordCredentials("CORP\\anna", "secret"), new DefaultConnectionAdvisor(Locale.US, TimeZone.getTimeZone("UTC")) {
            @Override
            public ClientFactory getClientFactory(final ConnectionInstanceData data) {
                return new OneAtATime();
            }
        });
    }

    /** TEE's own clients, but version control's, which else downloads and uploads eight files at once in any order. */
    private static final class OneAtATime extends DefaultClientFactory {
        @Override
        @SuppressWarnings("rawtypes")
        public Object newClient(final Class type, final TFSConnection connection) {
            if (type != VersionControlClient.class) {
                return super.newClient(type, connection);
            }
            try {
                final Constructor<VersionControlClient> constructor = VersionControlClient.class.getDeclaredConstructor(TFSTeamProjectCollection.class, _RepositorySoap.class,
                    _RepositoryExtensionsSoap.class, _Repository4Soap.class, _Repository5Soap.class, int.class, int.class);
                constructor.setAccessible(true);
                return constructor.newInstance(connection, connection.getWebService(_RepositorySoap.class), connection.getWebService(_RepositoryExtensionsSoap.class),
                    connection.getWebService(_Repository4Soap.class), connection.getWebService(_Repository5Soap.class), 1, 5);
            } catch (final ReflectiveOperationException e) {
                throw new IllegalStateException(e);
            }
        }
    }

    private interface Call {
        void run() throws Exception;
    }

    /** Tells the test what comes next, then does it; what it fails with is said and counted, and the rest goes on. */
    private static void call(final String purpose, final String method, final Call call) throws IOException {
        final HttpURLConnection connection = (HttpURLConnection) told.openConnection(Proxy.NO_PROXY);
        connection.setRequestMethod("POST");
        connection.setDoOutput(true);
        try (OutputStream body = connection.getOutputStream()) {
            body.write((method + "\n" + purpose).getBytes(StandardCharsets.UTF_8));
        }
        if (connection.getResponseCode() != 200) {
            throw new IOException("the test answered " + connection.getResponseCode());
        }
        try {
            call.run();
        } catch (final Exception e) {
            wrong++;
            System.out.println("FAILED: " + purpose);
            e.printStackTrace(System.out);
        }
    }

    private static void expect(final String what, final List<String> read, final String... expected) {
        if (!read.equals(Arrays.asList(expected))) {
            wrong++;
            System.out.println("WRONG: " + what + "\n  the server has " + String.join("\n                 ", expected) + "\n  TEE read       " + String.join("\n                 ", read));
        }
    }

    private static List<String> names(final Object... values) {
        final List<String> read = new ArrayList<>();
        for (final Object value : values) {
            read.add(String.valueOf(value));
        }
        return read;
    }

    private static List<String> items(final Item[] items) {
        final List<String> read = new ArrayList<>();
        for (final Item item : items) {
            read.add(item.getChangeSetID() + " " + item.getServerItem() + " " + item.getItemType().toUIString() + " " + item.getEncoding().getCodePage() + " " + item.getContentLength());
        }
        return read;
    }

    private static List<String> pending(final PendingChange[] changes) {
        final List<String> read = new ArrayList<>();
        for (final PendingChange change : changes) {
            read.add(change.getChangeType().toUIString(true) + " " + change.getServerItem());
        }
        Collections.sort(read);
        return read;
    }

    private static List<String> changes(final Change[] changes) {
        final List<String> read = new ArrayList<>();
        for (final Change change : changes) {
            read.add(change.getChangeType().toUIString(true) + " " + change.getItem().getServerItem());
        }
        Collections.sort(read);
        return read;
    }

    /** What a get came to: its operations, the files it updated, its failures and its conflicts. */
    private static List<String> status(final GetStatus status) {
        return names(status.getNumOperations() + " " + status.getNumUpdated() + " " + status.getNumFailures() + " " + status.getNumConflicts());
    }

    private static Change[] page(final VersionControlClient client, final ItemSpec last) {
        return client.getChangesForChangeset(264, false, 3, last, NO_FILTERS, false);
    }

    /** Downloads a file and holds it to the MD5 TEE read for it, and to the file it should be. */
    private static void download(final VersionControlClient client, final String path, final Path same) throws Exception {
        final Item item = client.getItem(path, LatestVersionSpec.INSTANCE, DeletedState.NON_DELETED, true);
        final ByteArrayOutputStream bytes = new ByteArrayOutputStream();
        client.downloadFileToStream(new DownloadSpec(item.getDownloadURL()), bytes, true);
        final String expected = hash(Files.readAllBytes(same));
        expect("the download", names(hash(bytes.toByteArray()), hex(item.getContentHashValue())), expected, expected);
    }

    /** Puts what the user is to have written into the workspace's folder. */
    private static void write(final String file) throws IOException {
        final Path to = work.resolve(file);
        Files.createDirectories(to.getParent());
        Files.copy(written.resolve(file), to, StandardCopyOption.REPLACE_EXISTING);
    }

    private static String local(final String file) {
        return work.resolve(file).toString();
    }

    private static String[] paths(final String... paths) {
        return paths;
    }

    private static ItemSpec[] specs(final String path, final RecursionType recursion) {
        return new ItemSpec[] {new ItemSpec(path, recursion)};
    }

    private static String hash(final String file) throws Exception {
        return hash(Files.readAllBytes(Paths.get(file)));
    }

    private static String hash(final byte[] bytes) throws Exception {
        return hex(MessageDigest.getInstance("MD5").digest(bytes));
    }

    private static String hex(final byte[] bytes) {
        final StringBuilder text = new StringBuilder();
        for (final byte one : bytes) {
            text.append(String.format(Locale.ROOT, "%02x", one));
        }
        return text.toString();
    }
}
