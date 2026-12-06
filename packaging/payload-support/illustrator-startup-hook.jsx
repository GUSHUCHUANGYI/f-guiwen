#target illustrator
(function(){
 function log(message){
  try{
   var f=new File(Folder.temp.fsName+'/GushuIllustratorTextToolsStartup.log');
   f.open('a');f.writeln(new Date().toString()+' '+message);f.close();
  }catch(ignored){}
 }
 log('hook executed');
 var bridge=__LAUNCHER_ROOT_EXPRESSION__+'\\start-listener.vbs';
 if(!new File(bridge).exists){log('bridge missing');return;}
 try{
  if(new File(bridge).execute()){log('hidden bridge requested');return;}
  log('hidden execute returned false');
 }catch(error){log('hidden execute failed: '+error);}
 bridge=__LAUNCHER_ROOT_EXPRESSION__+'\\start-after-open.cmd';
 try{
  system.callSystem('cmd.exe /d /c start "" /b "'+bridge.replace(/"/g,'""')+'"');
  log('fallback requested');
 }catch(error){log('fallback failed: '+error);}
}());
