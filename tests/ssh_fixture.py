"""Loopback-only SSH/SFTP fixture; test credentials, temporary isolated filesystem."""
import stat, posixpath, os, socket, threading, tempfile, time, pathlib, paramiko, struct, json
ROOT = pathlib.Path(tempfile.mkdtemp(prefix='mist-sftp-test-'))
KEY = paramiko.RSAKey.generate(2048)
READ_BYTES = {}
# Model POSIX link metadata over SFTP without requiring Windows symlink privileges.
LINK_ROOT = '/__test_folder_links__'
LINK_TARGET = '/__test_link_target__'
(ROOT / LINK_ROOT[1:]).mkdir()
(ROOT / LINK_ROOT[1:] / 'ordinary').write_bytes(b'ordinary')
(ROOT / LINK_TARGET[1:]).mkdir()
(ROOT / LINK_TARGET[1:] / 'content').write_bytes(b'linked')
LINKS = {LINK_ROOT + '/local_opp': LINK_TARGET, LINK_ROOT + '/alias': LINK_TARGET,
         LINK_ROOT + '/file': LINK_TARGET + '/content', LINK_ROOT + '/broken': '/__missing__',
         LINK_ROOT + '/self': LINK_ROOT + '/self', LINK_TARGET + '/parent': LINK_ROOT}
SPECIAL = LINK_ROOT + '/pipe'
class Handle(paramiko.SFTPHandle):
    def read(self, offset, length):
        data = super().read(offset, length)
        if isinstance(data, bytes) and getattr(self, 'path', '') != '/__test_read_counts__.json':
            READ_BYTES[self.path] = READ_BYTES.get(self.path, 0) + len(data)
        return data
    def write(self, offset, data):
        if getattr(self, 'drop_edit', False):
            self.writefile.write(data[:16]);self.writefile.flush()
            self.transport.close();return paramiko.SFTP_FAILURE
        return super().write(offset,data)
    def stat(self):
        try: return paramiko.SFTPAttributes.from_stat(os.fstat(self.readfile.fileno()))
        except OSError as e: return paramiko.SFTPServer.convert_errno(e.errno)
class Server(paramiko.ServerInterface):
    def check_auth_password(self, username, password):
        return paramiko.AUTH_SUCCESSFUL if (username,password)==('mist-test','test-only') else paramiko.AUTH_FAILED
    def get_allowed_auths(self, username): return 'password'
    def check_channel_request(self, kind, chanid): return paramiko.OPEN_SUCCEEDED if kind=='session' else paramiko.OPEN_FAILED_ADMINISTRATIVELY_PROHIBITED
    def check_channel_pty_request(self,*args): return True
    def check_channel_window_change_request(self,*args): return True
    def check_channel_shell_request(self,channel):
        def echo():
            try:
                channel.send(b'Mist SSH fixture ready\r\n')
                while True:
                    data=channel.recv(32768)
                    if not data: break
                    if b"__TEST_DROP_TRANSPORT__" in data:
                        channel.get_transport().close(); break
                    if b"__TEST_CLOSE_SHELL__" in data:
                        channel.close(); break
                    channel.send(data)
            except Exception: pass
        threading.Thread(target=echo,daemon=True).start(); return True
class Files(paramiko.SFTPServerInterface):
    def __init__(self, server, *args, **kwargs):
        super().__init__(server,*args,**kwargs);self.transport=server.transport
    def local(self,path):
        candidate=(ROOT / path.lstrip('/')).resolve()
        if not candidate.is_relative_to(ROOT): raise OSError('outside fixture')
        return candidate
    def canonicalize(self,path):
        path = posixpath.normpath('/' + path.lstrip('/'))
        return LINKS.get(path, path)
    def list_folder(self,path):
        try:
            result=[]
            for p in self.local(path).iterdir():
                a=paramiko.SFTPAttributes.from_stat(p.stat());a.filename=p.name;result.append(a)
            for entry in [*LINKS, SPECIAL]:
                if posixpath.dirname(entry) == path:
                    a=self.lstat(entry);a.filename=posixpath.basename(entry);result.append(a)
            return result
        except OSError as e:return paramiko.SFTPServer.convert_errno(e.errno)
    def stat(self,path):
        try:return paramiko.SFTPAttributes.from_stat(self.local(path).stat())
        except OSError as e:return paramiko.SFTPServer.convert_errno(e.errno)
    def lstat(self,path):
        if path in LINKS or path == SPECIAL:
            a=paramiko.SFTPAttributes()
            a.st_mode = (stat.S_IFIFO if path == SPECIAL else stat.S_IFLNK) | 0o777
            return a
        return self.stat(path)
    def open(self,path,flags,attr):
        try:
            if posixpath.basename(path).startswith('.terminal-upload-'):
                parent = posixpath.basename(posixpath.dirname(path))
                if parent == '__deny_upload__': return paramiko.SFTP_PERMISSION_DENIED
                if parent == '__fail_upload__': return paramiko.SFTP_FAILURE
            if path == '/__test_read_counts__.json' and not flags & (os.O_WRONLY | os.O_RDWR):
                self.local(path).write_text(json.dumps(READ_BYTES), encoding='utf-8')
            fd=os.open(self.local(path),flags|getattr(os,'O_BINARY',0),0o600)
            f=os.fdopen(fd,'r+b' if flags & os.O_RDWR else 'wb' if flags & os.O_WRONLY else 'rb')
            h=Handle(flags);h.readfile=f;h.writefile=f;h.path=path
            flag=ROOT/'__drop_next_edit__'
            if '.terminal-edit-' in path and flag.exists():
                flag.unlink();h.drop_edit=True;h.transport=self.transport
            return h
        except OSError as e:return paramiko.SFTPServer.convert_errno(e.errno)
    def mkdir(self,path,attr):
        try:self.local(path).mkdir();return paramiko.SFTP_OK
        except OSError as e:return paramiko.SFTPServer.convert_errno(e.errno)
    def rename(self,old,new):
        if posixpath.basename(old).startswith('.terminal-upload-') and posixpath.basename(new) == '__deny_rename__':
            return paramiko.SFTP_PERMISSION_DENIED
        try:self.local(old).rename(self.local(new));return paramiko.SFTP_OK
        except OSError as e:return paramiko.SFTPServer.convert_errno(e.errno)
    def posix_rename(self,old,new):
        try:os.replace(self.local(old),self.local(new));return paramiko.SFTP_OK
        except OSError as e:return paramiko.SFTPServer.convert_errno(e.errno)
    def chattr(self,path,attr):
        try:paramiko.SFTPServer.set_file_attr(str(self.local(path)),attr);return paramiko.SFTP_OK
        except OSError as e:return paramiko.SFTPServer.convert_errno(e.errno)
    def remove(self,path):
        try:self.local(path).unlink();return paramiko.SFTP_OK
        except OSError as e:return paramiko.SFTPServer.convert_errno(e.errno)
    def rmdir(self,path):
        try:self.local(path).rmdir();return paramiko.SFTP_OK
        except OSError as e:return paramiko.SFTPServer.convert_errno(e.errno)
class SftpServer(paramiko.SFTPServer):
    def _send_server_version(self):
        kind,data=self._read_packet()
        if kind!=paramiko.sftp.CMD_INIT:raise paramiko.SFTPError('Expected INIT')
        msg=paramiko.Message();msg.add_int(3);msg.add('posix-rename@openssh.com','1')
        self._send_packet(paramiko.sftp.CMD_VERSION,msg)
        return struct.unpack('>I',data[:4])[0]
def connection(sock):
    transport=paramiko.Transport(sock);transport.add_server_key(KEY)
    transport.set_subsystem_handler('sftp',SftpServer,Files)
    try:
        server=Server();server.transport=transport;transport.start_server(server=server)
        while transport.is_active():time.sleep(.1)
    finally:transport.close()
sock=socket.socket();sock.bind(('127.0.0.1',22992));sock.listen(10)
print('SSH fixture listening on 127.0.0.1:22992',flush=True)
while True:
    client,_=sock.accept();threading.Thread(target=connection,args=(client,),daemon=True).start()
