using Naruto.Server.Core;

// 实例化并直接启动，逻辑会停在这里直到服务器关闭
var server = new NarutoServer(9999);
server.Start();