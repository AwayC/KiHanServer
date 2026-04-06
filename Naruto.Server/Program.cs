using Naruto.Server.Core;
using Naruto.Server.Test;

var server = new NarutoServer(9999);

#if DEBUG
NetWorkTest.Run();
#endif


server.Start();