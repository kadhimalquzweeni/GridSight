using GridSight.Api.Storage;
using Xunit;
namespace GridSight.Tests;
public sealed class NetworkAssetCatalogTests
{
 [Fact] public async Task PersistsHierarchyAndDatasetLinksAcrossRestart()
 {
  var root=Path.Combine(Path.GetTempPath(),"GridSightNetworkTests",Guid.NewGuid().ToString("N"));
  try {
   var c=new NetworkAssetCatalog(root);
   var n=await c.CreateAsync(new("Network","North network",null,null,null,null,null,null,null));
   var r=await c.CreateAsync(new("Route","North route",n.Id,"R-01",null,null,null,null,null));
   var circuit=await c.CreateAsync(new("Circuit","Circuit 11",r.Id,"C-11",null,null,null,null,null));
   var a=await c.CreateAsync(new("Support","Pole 100",circuit.Id,"P-100",null,null,null,null,null));
   var b=await c.CreateAsync(new("Support","Pole 101",circuit.Id,"P-101",null,null,null,null,null));
   var span=await c.CreateAsync(new("Span","Span 100-101",circuit.Id,"S-100-101","In service",null,a.Id,b.Id,new Dictionary<string,string>{{"voltage","33 kV"}}));
   var link=await c.AddLinkAsync(span.Id,Guid.NewGuid(),"LiDAR survey");
   var restarted=new NetworkAssetCatalog(root);
   Assert.Equal(6,(await restarted.GetAssetsAsync()).Count);
   Assert.Equal("Span",(await restarted.GetAssetAsync(span.Id))!.AssetType);
   Assert.Equal(link.Id,Assert.Single(await restarted.GetLinksAsync(span.Id)).Id);
   await Assert.ThrowsAsync<InvalidOperationException>(()=>restarted.DeleteAsync(circuit.Id));
   await Assert.ThrowsAsync<InvalidOperationException>(()=>restarted.DeleteAsync(span.Id));
  } finally {try{if(Directory.Exists(root))Directory.Delete(root,true);}catch(IOException){}}
 }
 [Fact] public async Task EnforcesParentTypesAndSpanSupportEndpoints()
 {
  var root=Path.Combine(Path.GetTempPath(),"GridSightNetworkTests",Guid.NewGuid().ToString("N"));
  try {
   var c=new NetworkAssetCatalog(root);
   var n=await c.CreateAsync(new("Network","Network",null,null,null,null,null,null,null));
   await Assert.ThrowsAsync<ArgumentException>(()=>c.CreateAsync(new("Circuit","Bad circuit",n.Id,null,null,null,null,null,null)));
   var r=await c.CreateAsync(new("Route","Route",n.Id,null,null,null,null,null,null));
   var circuit=await c.CreateAsync(new("Circuit","Circuit",r.Id,null,null,null,null,null,null));
   var support=await c.CreateAsync(new("Support","Pole",circuit.Id,null,null,null,null,null,null));
   await Assert.ThrowsAsync<ArgumentException>(()=>c.CreateAsync(new("Span","Invalid span",circuit.Id,null,null,null,support.Id,null,null)));
   await Assert.ThrowsAsync<ArgumentException>(()=>c.CreateAsync(new("Network","Nested network",n.Id,null,null,null,null,null,null)));
  } finally {try{if(Directory.Exists(root))Directory.Delete(root,true);}catch(IOException){}}
 }
 [Fact] public async Task PreventsDeletionOfSupportsReferencedBySpans()
 {
  var root=Path.Combine(Path.GetTempPath(),"GridSightNetworkTests",Guid.NewGuid().ToString("N"));
  try {
   var c=new NetworkAssetCatalog(root);
   var n=await c.CreateAsync(new("Network","N",null,null,null,null,null,null,null));
   var r=await c.CreateAsync(new("Route","R",n.Id,null,null,null,null,null,null));
   var circuit=await c.CreateAsync(new("Circuit","C",r.Id,null,null,null,null,null,null));
   var otherCircuit=await c.CreateAsync(new("Circuit","C2",r.Id,null,null,null,null,null,null));
   var a=await c.CreateAsync(new("Support","A",circuit.Id,null,null,null,null,null,null));
   var b=await c.CreateAsync(new("Support","B",circuit.Id,null,null,null,null,null,null));
   await c.CreateAsync(new("Span","A-B",circuit.Id,null,null,null,a.Id,b.Id,null));
   await Assert.ThrowsAsync<InvalidOperationException>(()=>c.DeleteAsync(a.Id));
   await Assert.ThrowsAsync<InvalidOperationException>(()=>c.UpdateAsync(a.Id,new("Support","A",otherCircuit.Id,null,null,null,null,null,null)));
  } finally {try{if(Directory.Exists(root))Directory.Delete(root,true);}catch(IOException){}}
 }
}