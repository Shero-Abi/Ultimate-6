#if DEBUG
using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using static Coast.SocketFinding;

namespace Coast;

internal static class CheckSocketCases
{
    // Construct byte buffers in the Windows UDP_OWNER_PID layouts, including PID,
    // port endianness and IPv6 scope space. No socket or network access in this test.
    internal static void Verify(TextWriter report){
        int accepted=0,blocked=0,mixtures=0;
        const int port=49165,pid=777;
        const string v4="127.0.0.1",v6="::1";
        (string Ip,int Port,int Pid) target=(v4,port,pid);
        void Case(SocketFinding expected,(string Ip,int Port,int Pid)[] rows,
                  int family=2,string fault="",int changeAt=0,bool mixed=false){
            int checks=0;
            CheckSocketTable.Owner State(){
                bool change=changeAt==++checks;
                return new(change && expected==PidChanged?pid+1:pid,!change || expected!=StateChanged);
            }
            uint Table(IntPtr dest,ref int length,bool sort,int af,int kind,uint reserved){
                if(sort || kind!=1 || reserved!=0 || af is not (2 or 23))throw new InvalidOperationException();
                string issue=af==family?fault:"";
                var data=rows.Where(r=>r.Ip.Contains(':')==(af==23)).ToArray();
                int stride=af==2?12:28;
                int bytes=4+data.Length*stride;
                if(dest==IntPtr.Zero){
                    length=issue switch {"tiny"=>1,"huge"=>int.MaxValue,_=>bytes};
                    return issue=="size"?5u:122u;
                }
                if(issue=="grow"){length+=stride;return 122;}
                if(issue=="read")return 5;
                if(issue=="oversized"){length++;return 0;}
                byte[] blob=new byte[bytes];
                BinaryPrimitives.WriteInt32LittleEndian(blob,issue switch {"negative"=>-1,"count"=>int.MaxValue,_=>data.Length});
                int offset=4;
                foreach(var r in data){
                    IPAddress.Parse(r.Ip).GetAddressBytes().CopyTo(blob,offset);
                    BinaryPrimitives.WriteUInt16BigEndian(blob.AsSpan(offset+stride-8),(ushort)r.Port);
                    BinaryPrimitives.WriteInt32LittleEndian(blob.AsSpan(offset+stride-4),r.Pid);
                    offset+=stride;
                }
                Marshal.Copy(blob,0,dest,bytes);
                length=issue=="truncated"?bytes-1:bytes;
                return 0;
            }
            var verdict=CheckSocketTable.Inspect(port,pid,State,Table);
            bool allowed=CheckSocketTable.AllowsLoopback(verdict);
            if(allowed)accepted++;else blocked++;
            if(mixed)mixtures++;
            if(verdict!=expected || allowed!=(expected is Ok or ExtraLocal))
                throw new InvalidOperationException($"Expected {expected}, got {verdict} (allowed={allowed})");
        }
        Case(Ok,[target]);
        Case(Ok,[("0.0.0.0",port,pid+1),target,("::",port,pid+1)]);
        Case(Missing,[]);
        Case(Missing,[(v4,port,pid+1)]);
        Case(WrongTarget,[("127.0.0.2",port,pid)]);
        Case(WrongTarget,[(v4,port+1,pid)]);
        Case(WrongTarget,[(v6,port,pid)]);
        Case(Duplicate,[target,target]);
        Case(ExtraLocal,[target,(v4,port+1,pid)]);
        Case(ExtraLocal,[(v6,port,pid),target]);
        Case(NonLoopback,[target,("192.0.2.30",port,pid)]);
        Case(NonLoopback,[("2001:db8::1",port,pid),target]);
        Case(Wildcard,[target,("0.0.0.0",port,pid)]);
        Case(Wildcard,[("::",port,pid),target]);
        Case(Wildcard,[target,(v4,port+1,pid),("::",port,pid)],mixed:true);
        Case(Wildcard,[("0.0.0.0",port,pid),target,(v6,port,pid)],mixed:true);
        Case(NonLoopback,[target,(v4,port+1,pid),("2001:db8::1",port,pid)],mixed:true);
        Case(NonLoopback,[("192.0.2.30",port,pid),target,(v6,port,pid)],mixed:true);
        Case(Duplicate,[target,(v6,port,pid),target],mixed:true);
        Case(SizeChanged,[target,(v4,port+1,pid)],23,"grow",mixed:true);
        Case(QueryFailed,[target,(v4,port+1,pid)],23,"read",mixed:true);
        Case(InvalidRows,[target,(v4,port+1,pid),(v6,port,pid)],23,"truncated",mixed:true);
        Case(PidChanged,[target,(v4,port+1,pid)],changeAt:4,mixed:true);
        Case(StateChanged,[target,(v4,port+1,pid)],changeAt:4,mixed:true);
        foreach(int family in new[]{2,23}){
            Case(SizeQueryFailed,[target],family,"size");
            Case(QueryFailed,[target],family,"read");
            Case(SizeChanged,[target],family,"grow");
            foreach(string issue in new[]{"tiny","huge","oversized"})Case(InvalidSize,[target],family,issue);
            foreach(string issue in new[]{"negative","count","truncated"})Case(InvalidRows,[target,(v6,port,pid)],family,issue);
            Case(InvalidRows,[target,(family==2?v4:v6,0,pid)]);
        }
        foreach(int step in new[]{1,2,3,4}){
            Case(PidChanged,[target],changeAt:step);
            Case(StateChanged,[target],changeAt:step);
        }
        if(accepted!=4 || blocked!=48 || mixtures!=10)throw new InvalidOperationException("Incomplete UDP cases");
        report.WriteLine($"PASS UDP cases: {accepted} allowed, {blocked} refused, {mixtures} mixed");
    }
}
#endif
