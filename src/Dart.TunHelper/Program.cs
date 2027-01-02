using Dart.Core.Runtime;
using Dart.Core.Storage;

FileUtils.UnpinProcessWorkingDirectoryFromInstallRoot();
return ElevatedTunHelperServer.IsHelperInvocation(args)
    ? ElevatedTunHelperServer.Run(args)
    : 2;
