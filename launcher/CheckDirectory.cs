#if DEBUG
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Windows.Threading;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using U6.Online;

namespace Coast;

internal partial class OnlineWindow
{
    // Failure paths never send an address, port or test listing to the live service.
    sealed class DirectoryFixture : HttpMessageHandler
    {
        internal string? Current,PublishedScope,PublishedTitle,PublishedDescription;
        internal int PublishedSlots;
        internal int Revoked;
        internal bool Drop,Expired,ValidJoin,RateLimit;
        internal string? SnapshotJson,ServerAfter,BlockAfter;
        internal bool Unauthorized;
        internal TaskCompletionSource? Hold;
        internal string Address="93.184.216.34";
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req,CancellationToken ct){
            using var body=JsonDocument.Parse(await req.Content!.ReadAsStringAsync(ct));
            string result="{}";
            switch(req.RequestUri!.AbsolutePath){
            case "/v1/register":if(RateLimit)return new(HttpStatusCode.TooManyRequests);break;
            case "/v1/rename":break;
            case "/v1/sync":
                if(Unauthorized)return new(HttpStatusCode.Unauthorized);
                ServerAfter=body.RootElement.GetProperty("serverAfter").GetString();
                BlockAfter=body.RootElement.GetProperty("blockAfter").GetString();
                result=SnapshotJson??throw new InvalidOperationException();break;
            case "/v1/contact":if(Hold!=null)await Hold.Task;break;
            case "/v1/publish":
                Current=body.RootElement.GetProperty("session").GetString();
                PublishedScope=body.RootElement.GetProperty("scope").GetString();
                if(PublishedScope=="public"){
                    PublishedTitle=body.RootElement.GetProperty("title").GetString();
                    PublishedDescription=body.RootElement.GetProperty("description").GetString();
                    PublishedSlots=body.RootElement.GetProperty("slots").GetInt32();
                }
                if(Hold!=null)await Hold.Task;
                if(Drop)throw new HttpRequestException();
                break;
            case "/v1/stop":
                if(Current==null || Current!=body.RootElement.GetProperty("session").GetString())
                    throw new InvalidOperationException();
                Revoked++;
                Current=null;
                break;
            case "/v1/renew" when Expired:return new(HttpStatusCode.Unauthorized);
            case "/v1/address":result=JsonSerializer.Serialize(new{ip=Address});break;
            case "/v1/join":
                if(Hold!=null)await Hold.Task;
                result=JsonSerializer.Serialize(new{title="Test lobby",target=(ValidJoin?Address:"127.0.0.1")+":43871 "+SixRuntime.FixturePin});break;
            default:throw new InvalidOperationException();
            }
            return new(HttpStatusCode.OK){Content=new StringContent(result)};
        }
    }

    static async Task CheckPublicLobby(string output) {
        var fake=new DirectoryFixture();
        var page=new OnlineWindow(output);
        page.directory?.Dispose();
        page.directory=new DirectoryClient(output,"https://fixture.invalid",fake);
        try {
            page.SelectRoute(false);
            Require(page.NeedsProfile && page.OnlineHost && page.hostBind=="","host requires sign-in");
            page.interfaces=()=>[("127.0.0.1","Loopback"),("169.254.1.1","link")];
            try {page.OnlineBind();throw new InvalidOperationException("allowed local fallback");}
            catch(Rejected e) when(e.Code=="six-bind"){}
            page.interfaces=()=>[("192.168.10.31","Home"),("10.0.0.2","Virtual")];
            Require(page.OnlineBind()=="192.168.10.31","active interface selection");
            await page.directory.Enable("Host",default);
            string local=SixRuntime.Share("Test lobby","192.168.10.31:30120",SixRuntime.FixturePin);
            string wan=await page.directory.Forwarded(local,default);
            Task Publish(string invite,CancellationToken cancel=default)=>page.PublishLobby(invite,12,"Coast",cancel,()=>true);
            try { await Publish(local); throw new InvalidOperationException("LAN listing accepted"); }
            catch(Rejected e) when(e.Code=="six-wan"){}
            Require(fake.Current==null,"no LAN listing");
            await Publish(wan);
            Require(page.advertised?.Session==fake.Current && fake.Current!=null && fake.PublishedScope=="public" &&
                fake.PublishedTitle=="Test lobby" && fake.PublishedSlots==12 && fake.PublishedDescription=="Coast" &&
                page.advertised?.PublicAddress==fake.Address && page.LeaseFresh(),"automatic online listing");
            fake.Address="8.8.8.8";
            try {await page.directory.Renew(page.advertised!,default);throw new InvalidOperationException("changed IP renewed");}
            catch(DirectoryClient.Failure e) when(e.Code==422){}
            await page.EndSharing();
            Require(fake.Current==null && fake.Revoked==1,"stop removes public entry");
            using var cancel=new CancellationTokenSource();
            fake.Hold=new();
            var pending=Publish(wan,cancel.Token);
            await Until(()=>fake.Current!=null);
            cancel.Cancel();
            fake.Hold.SetResult();
            try {await pending;throw new InvalidOperationException("late publication accepted");}
            catch(OperationCanceledException){}
            Require(fake.Current==null && fake.Revoked==2 && page.advertised==null,"late listing withdrawn");
            fake.Hold=null;
            fake.Drop=true;
            try {await Publish(wan);throw new InvalidOperationException("unconfirmed publication accepted");}
            catch(System.Net.Http.HttpRequestException){}
            Require(fake.Current==null && fake.Revoked==3 && page.advertised==null,"unconfirmed listing withdrawn");
        } finally {
            page.Close();
            await Until(()=>page.finished);
        }
    }

    static void CheckSharing(string output,string invite,Action<bool,string> check){
        var fake=new DirectoryFixture();
        using var client=new DirectoryClient(Path.Combine(output,"fixture"),"https://fixture.invalid",fake);
        var page=new OnlineWindow(Path.Combine(output,"page"));
        page.directory?.Dispose();
        page.directory=client;
        var wan=SixRuntime.Share("Test lobby",fake.Address+":43871",SixRuntime.FixturePin,true);
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        var run=Exercise();
        if(!run.IsCompleted){
            var frame=new DispatcherFrame();
            run.GetAwaiter().OnCompleted(()=>frame.Continue=false);
            Dispatcher.PushFrame(frame);
        }
        run.GetAwaiter().GetResult();

        async Task Exercise(){
            await client.Enable("Pilot",default);
            await client.Rename("0",default);
            fake.SnapshotJson=JsonSerializer.Serialize(new DirectoryClient.Snapshot(new(new string('e',16),"0"),
                [new(new string('a',16),"1","friends")],[]));
            var digits=await client.Sync(default);
            check(digits.Me.Name=="0" && digits.Contacts.Single().Name=="1" && !Wire.Label("0"),
                "Single digits are directory names only");
            try{await client.Rename("A",default);throw new InvalidOperationException();}
            catch(DirectoryClient.Failure e) when(e.Code==400){check(true,"One-letter name still invalid");}
            var retryPath=Path.Combine(output,"retry");
            using(var retry=new DirectoryClient(retryPath,"https://fixture.invalid",new DirectoryFixture{RateLimit=true})){
                try{await retry.Enable("Pilot",default);throw new InvalidOperationException();}
                catch(DirectoryClient.Failure e) when(e.Code==429){check(!retry.Saved && !retry.Enabled,"A failed registration is not a saved sign-in");}
            }
            using(var retry=new DirectoryClient(retryPath,"https://fixture.invalid",new DirectoryFixture())){
                check(!retry.Saved,"Registration stays pending across restart");
                await retry.Enable("Pilot",default);
                check(retry.Saved && retry.Enabled,"Pending registration can be retried");
            }
            var large=new DirectoryClient.Snapshot(new(new string('e',16),"Pilot"),
                Enumerable.Range(0,400).Select(i=>new DirectoryClient.Contact(i.ToString("x16"),new string('遊',32),"friends")).ToArray(),
                Enumerable.Range(0,150).Select(i=>new DirectoryClient.Listing(i.ToString("x64"),new string('遊',32),12,"public",null,
                    i.ToString("x64"),new string('遊',200))).ToArray());
            fake.SnapshotJson=JsonSerializer.Serialize(large);
            check(fake.SnapshotJson.Length>131072 && (await client.Sync(default)).Servers.Length==150,"Large valid sync fits the production byte limit");
            fake.SnapshotJson=new string(' ',DirectoryClient.MaxSnapshotBytes+1);
            try{await client.Sync(default);throw new InvalidOperationException();}
            catch(DirectoryClient.Failure e) when(e.Code==413){check(true,"Oversized response has a distinct error");}
            fake.Drop=true;
            try{await client.Publish("public",wan,10,default);throw new InvalidOperationException();}
            catch(HttpRequestException){check(fake.Current==null && fake.Revoked==1,"Lost publish response revokes the exact session");}
            fake.Drop=false;
            page.advertised=await client.Publish("friends",wan,10,default);
            page.scope="friends";
            page.AccountClick(page,new RoutedEventArgs());
            await page.networkWork;
            check(!client.Enabled && fake.Current==null && fake.Revoked==2,"Sign-out revokes friend listing");
            await client.Enable("Pilot",default);
            check(page.advertised==null && page.scope==null,"Sign-in cannot resume sharing");
            var code=await client.Publish("code",wan,10,default);
            fake.Address="8.8.8.8";
            try{await client.Renew(code,default);throw new InvalidOperationException();}
            catch(DirectoryClient.Failure e) when(e.Code==422){check(true,"WAN code cannot renew after IP change");}
            await client.Stop(code,default);
            var lan=await client.Publish("code",invite,10,default);
            fake.Expired=true;
            try{await client.Renew(lan,default);throw new InvalidOperationException();}
            catch(DirectoryClient.Failure e) when(e.Code==401){check(true,"Expired profile rejected");}
            await client.Stop(lan,default);
            try{await client.Join(new(lan.Session,"Test lobby",10,"public",null),default);throw new InvalidOperationException();}
            catch(DirectoryClient.Failure e) when(e.Code==502){check(true,"Directory cannot redirect joins to loopback");}
            fake.ValidJoin=true;
            var id=new string('d',64);
            page.SetSnapshot(new(new(new string('e',16),"Pilot"),[],[new(lan.Session,"Test lobby",10,"public",null,id)]));
            page.Home();
            var initial=page.snapshot!;
            string server="public:"+id,block=new string('b',16);
            page.SetSnapshot(initial with {NextServer=server,NextBlock=block});
            fake.SnapshotJson=JsonSerializer.Serialize(initial with {Servers=[],NextBlock=block});
            page.PageClick(page.ServerNext,new());
            await page.networkWork;
            check(fake.ServerAfter==server && page.ServerFirst.Visibility==Visibility.Visible &&
                page.selected==null && !page.selectionEnded,"Next server page clears old selection");
            fake.SnapshotJson=JsonSerializer.Serialize(initial with {Servers=[]});
            page.PageClick(page.BlockNext,new());
            await page.networkWork;
            check(fake.ServerAfter==server && fake.BlockAfter==block && page.BlockFirst.Visibility==Visibility.Visible,
                "Block paging keeps the server page");
            fake.SnapshotJson=JsonSerializer.Serialize(initial);
            page.PageClick(page.ServerFirst,new());
            await page.networkWork;
            page.PageClick(page.BlockFirst,new());
            await page.networkWork;
            check(fake.ServerAfter=="" && fake.BlockAfter=="" && page.selected?.Session==lan.Session,"Return to first pages");
            fake.SnapshotJson="{}";
            page.SyncClick(page,new());
            await page.networkWork;
            check(page.staleSnapshot && page.selected?.Session==lan.Session,"Failed refresh keeps previous list marked stale");
            fake.SnapshotJson=JsonSerializer.Serialize(initial);
            fake.Unauthorized=true;
            page.SyncClick(page,new());
            await page.networkWork;
            check(!client.Enabled && !client.Saved && page.snapshot==null,"Expired sign-in offers fresh registration");
            fake.Unauthorized=false;
            page.PlayerName.Text="Pilot";
            page.AccountClick(page,new());
            await page.networkWork;
            check(client.Enabled && !page.staleSnapshot && page.selected?.Session==lan.Session,"Expired profile recovers");
            fake.Hold=new();
            page.JoinSelected(page,new());
            page.Filter.Text="another";
            fake.Hold.SetResult();
            await page.networkWork;
            check(page.browsing && page.RemoteCommand.Text=="","Late invitation ignored after search changes");
            page.Filter.Clear();
            fake.Hold=new();
            page.FriendCode.Text=new string('a',16);
            page.RequestClick(page,new());
            page.FriendCode.Text=new string('b',16);
            fake.Hold.SetResult();
            await page.networkWork;
            check(page.FriendCode.Text==new string('b',16),"New friend draft survived previous request");
            fake.Hold=null;
            page.advertised=await client.Publish("code",invite,10,default);
            page.scope="code";
            page.ConfirmLease(Environment.TickCount64);
            check(page.LeaseFresh(),"New code active");
            page.leaseConfirmed-=120001;
            check(!page.LeaseFresh() && page.advertised==null && !page.expiryTimer.IsEnabled,"Expired code cannot be copied");
            await page.withdrawal;
            page.JoinSelected(page,new());
            await page.networkWork;
            check(page.remote && !page.browsing && page.six==null && page.Trust.IsChecked==false && page.PublicJoin.IsChecked==false &&
                page.joiningId==id && SixRuntime.Invitation(page.RemoteCommand.Text,true).Address==fake.Address+":43871",
                "Selected listing opens guest route without automatic trust or launch");
            page.RemoteCommand.Clear();
            check(page.joiningId==null,"Changing destination detaches history");
            await page.CloseDirectory();
        }
    }

    internal void CheckListings()
    {
        void Require(bool pass,string stage){
            if(!pass)throw new InvalidOperationException("Directory: "+stage);
        }
        // Render-only snapshots for the isolated Debug shell. Never send these hosts to the service.
        directory?.Dispose();
        directory=new DirectoryClient(folder,"https://fixture.invalid",new DirectoryFixture());
        Task.Run(()=>directory.Enable("Pilot",default)).GetAwaiter().GetResult();
        var me=new DirectoryClient.Account(new string('e',16),"Pilot");
        var friend=new DirectoryClient.Contact(new string('f',16),"Sam_RP","friends");
        var shared=new DirectoryClient.Listing(new string('1',64),"Abendrunde",12,"friends",friend.Id,new string('d',64),"Treffpunkt am Leuchtturm");
        var visible=new DirectoryClient.Listing(new string('2',64),"Cruise",6,"public",null,new string('c',64),"Küstenstraße");
        var third=new DirectoryClient.Listing(new string('3',64),"Team",8,"public",null,new string('a',64),null);
        snapshot=new(me,[friend,new(new string('b',16),"Wellen","received")],[shared,visible,third]);
        DrawNetwork();
        Require(selected==shared && ServerCards.Items.Count==2,"no duplicate hero");
        ToggleStar(this,new());
        var stored=File.ReadAllText(BookFile);
        Require(stored.Contains(shared.ServerId!) && !stored.Contains(shared.Session) && !stored.Contains(shared.Title) &&
            !stored.Contains(friend.Id),"opaque favorites");
        SelectBook(null);
        shared=shared with {Session=new string('4',64)};
        snapshot=snapshot with {Servers=[visible,shared,third]};
        Display(View.Saved);
        Require(selected==shared && ServerCards.Items.Count==0,"favorite restored after host restart");
        Display(View.Public);
        Require(selected==visible && ServerCards.Items.Count==1,"public filter");
        Display(View.Shared);
        Require(selected==shared && ServerCards.Items.Count==0,"friend filter");
        Display(View.Recent);
        Require(selected==null && Feature.Visibility==Visibility.Collapsed,"browsing does not mark a session played");
        joiningId=shared.ServerId;
        RecordConnection();
        joiningId=null;
        DrawNetwork();
        Require(selected==shared && ServerCards.Items.Count==0,"confirmed recent session");
        ToggleStar(this,new());
        Display(View.Saved);
        Require(selected==null && ServerCards.Items.Count==0,"favorite removed");
        Display(View.All);
        Require(selected==shared,"recent host first");
        SetSnapshot(snapshot with {Servers=[visible,third]});
        DrawNetwork();
        Require(selected==null && Feature.Visibility==Visibility.Collapsed && ServerCards.Items.Count==2 &&
            NoServers.Visibility==Visibility.Visible,"expired selection does not switch the join target");
        SetSnapshot(snapshot with {Servers=[visible,shared,third]});
        DrawNetwork();
        Require(selected==shared && Feature.Visibility==Visibility.Visible && NoServers.Visibility!=Visibility.Visible,
            "Previous selection returns when visible again");
        var original=book;
        WriteBook(book with {Saved=Enumerable.Range(0,1000).Select(i=>i.ToString("x64")).ToArray()});
        ApplyFilter();
        ManageStars.IsExpanded=true;
        Require(StarList.Items.Count==1000,"All offline favorites manageable");
        StarList.SelectedIndex=0;
        RemoveStarClick(this,new());
        Require(book.Saved.Length==999 && book.Recent.SequenceEqual(original.Recent),"Free a slot without losing history");
        ManageStars.IsExpanded=false;
        WriteBook(original);
        Display(View.All);
    }

    internal static int CheckDirectory(string output,string origin)
    {
        if(Directory.Exists(output))throw new IOException("Use a fresh test directory.");
        Directory.CreateDirectory(output);
        using var log=new StreamWriter(Path.Combine(output,"directory.log")){AutoFlush=true};
        void Assert(bool ok,string name){
            if(!ok)throw new InvalidOperationException(name);
            log.WriteLine("PASS "+name);
        }
        try{
            var desktop=Directory.CreateDirectory(Path.Combine(output,"desktop")).FullName;
            if(origin.StartsWith("https://",StringComparison.Ordinal))
                Assert(DirectoryClient.Service==origin,"HTTPS origin embedded for all players");
            var browser=new OnlineWindow(desktop);
            browser.Home();
            Assert(!browser.Connected,"No directory sign-in on first run");
            string invitation=SixRuntime.Share("Test lobby","192.168.3.12:43871",SixRuntime.FixturePin);
            var (ticket,text)=DirectoryClient.Seal(invitation);
            var tampered=Convert.FromBase64String(text);
            tampered[^1]^=1;
            try{DirectoryClient.Unseal(ticket.Code!,Convert.ToBase64String(tampered));return 2;}
            catch(AuthenticationTagMismatchException){log.WriteLine("PASS tamper rejected");}
            CheckSharing(output,invitation,Assert);
            var data=Task.Run(Exercise).GetAwaiter().GetResult();
            browser.snapshot=data;
            browser.directory?.Dispose();
            // The UI fixture uses an isolated identity, never an existing player's profile.
            browser.directory=new DirectoryClient(Path.Combine(output,"ui"),origin);
            browser.CloudSettings.Visibility=Visibility.Visible;
            Task.Run(()=>browser.directory.Enable("LayoutCheck",default)).GetAwaiter().GetResult();
            try{
                browser.DrawNetwork();
                Assert(browser.Feature.Visibility==Visibility.Visible && browser.selected?.Title=="Test lobby" &&
                    browser.ServerCards.Items.Count==0,"Server list from snapshot without duplicate rows");
                Shell.DrawOnline(browser,output,"directory",1060,670);
                browser.Display(View.Friends);
                Assert(browser.OnlineContacts.Children.Count==1 && browser.RemoteContacts.Visibility==Visibility.Visible &&
                    browser.FriendCode.Visibility==Visibility.Visible && browser.ShareFriend.IsEnabled,"Confirmed friends and actions");
                Shell.DrawOnline(browser,output,"social",760,550);
                browser.ShowProfile(false);
                Shell.DrawOnline(browser,output,"profile",1000,700);
                browser.SelectRoute(true);
                browser.RemoteCommand.Text=ticket.Code;
                Assert(browser.Redeem.Visibility==Visibility.Visible && !browser.Trust.IsEnabled,"No trust before code resolution");
                browser.FillInvitation(invitation);
                Assert(browser.PublicJoin.IsChecked==false && browser.Trust.IsChecked==false,"Trust requires user action");
            }finally{
                Task.Run(()=>browser.directory.Delete(default)).GetAwaiter().GetResult();
                browser.directory.Dispose();
            }
            return 0;
            async Task<DirectoryClient.Snapshot> Exercise(){
                using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(60));
                var ct=deadline.Token;
                using var a=new DirectoryClient(Path.Combine(output,"a"),origin);
                using var b=new DirectoryClient(Path.Combine(output,"b"),origin);
                try{
                    await a.Enable("TestPilot",ct);
                    await b.Enable("TestDriver",ct);
                    var host=(await a.Sync(ct)).Me;
                    var guest=(await b.Sync(ct)).Me;
                    Assert(host.Id!=guest.Id,"Separate profiles");
                    foreach(var blocked in new[]{"Admin","0","Sex"}){
                        try{await b.Rename(blocked,ct);throw new InvalidOperationException();}
                        catch(DirectoryClient.Failure e) when(e.Code==409 && e.NameUnavailable){
                            Assert(NetworkMessage(e)!=NetworkMessage(new DirectoryClient.Failure(409)),"Reserved or blocked name explained");
                        }
                    }
                    Assert((await b.Sync(ct)).Me.Name==guest.Name,"Denied name leaves the original intact");
                    a.Disable();
                    await a.Enable("",ct);
                    Assert((await a.Sync(ct)).Me.Id==host.Id,"Windows-protected sign-in restored");
                    await b.Change(host.Id,"request",ct);
                    Assert((await a.Sync(ct)).Contacts.Single().State=="received","Incoming request");
                    Assert((await b.Sync(ct)).Contacts.Single().Name==host.Id,"Pending contact cannot read recipient name");
                    await a.Change(guest.Id,"accept",ct);
                    var snapshot=await b.Sync(ct);
                    Assert(snapshot.Contacts.Single().State=="friends","Mutual friendship");
                    if(origin.StartsWith("https://",StringComparison.Ordinal)){
                        var address=await a.Forwarded(invitation,ct);
                        var endpoint=SixRuntime.Invitation(address,true);
                        Assert(endpoint.Address.EndsWith(":43871") && RouterLease.PublicIPv4(endpoint.Address.Split(':')[0]),
                            "Own external address lookup without publication");
                        // The only eligible recipient is our second disposable test profile.
                        // Test directory metadata and consent. Never open a socket or publish publicly.
                        async Task<DirectoryClient.Listing> FriendsOnly(){
                            var listing=await a.Publish("friends",address,10,ct," Am Pier! ");
                            try{
                                var item=(await b.Sync(ct)).Servers.Single(s=>s.Session==listing.Session);
                                Assert(item.Description=="Am Pier!" && item.ServerId?.Length==64 && item.Friend==host.Id &&
                                    await b.Join(item,ct)==address,"Friends-only description and destination");
                                return item;
                            }finally{await a.Stop(listing,default);}
                        }
                        var first=await FriendsOnly();
                        Assert((await FriendsOnly()).ServerId==first.ServerId,"Favorites survive a session restart");
                        await a.ResetServerId(ct);
                        Assert((await FriendsOnly()).ServerId!=first.ServerId,"Revoked favorite identity replaced");
                    }
                    var lease=await a.Publish("code",invitation,10,ct);
                    Assert(!(await b.Sync(ct)).Servers.Any(x=>x.Session==lease.Session),"No listing for encrypted invitation");
                    await a.Renew(lease,ct);
                    Assert(await b.Resolve(lease.Code!,ct)==invitation,"Complete invitation, custom UDP port and fingerprint");
                    await a.Stop(lease,ct);
                    try{await b.Resolve(lease.Code!,ct);throw new Exception("Stale code");}
                    catch(DirectoryClient.Failure e) when(e.Code==404){log.WriteLine("PASS revoked code");}
                    await a.Change(guest.Id,"block",ct);
                    Assert((await b.Sync(ct)).Contacts.Length==0,"Block hides relationship");
                    await a.Change(guest.Id,"remove",ct);
                    // Synthetic display row only. Never publish a public test listing.
                    return snapshot with {Servers=[new(lease.Session,"Test lobby",10,"friends",host.Id)]};
                }finally{
                    try{if(a.Enabled)await a.Delete(default);}
                    finally{if(b.Enabled)await b.Delete(default);}
                }
            }
        }catch(Exception e){
            log.WriteLine("FAIL "+e.GetType().Name+(e is DirectoryClient.Failure f?" "+f.Code:""));
            log.WriteLine(e.StackTrace);
            return 1;
        }
    }
}
#endif
