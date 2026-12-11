/* Map providers use official public JavaScript APIs. Route storage/output is always WGS84. */
const Coordinates = (() => {
  const pi = Math.PI, a = 6378245, ee = 0.006693421622965943;
  const outside = (lat, lng) => lng < 72.004 || lng > 137.8347 || lat < .8293 || lat > 55.8271;
  function delta(lat,lng) {
    const x=lng-105,y=lat-35;
    let dlat=-100+2*x+3*y+.2*y*y+.1*x*y+.2*Math.sqrt(Math.abs(x));
    dlat+=(20*Math.sin(6*x*pi)+20*Math.sin(2*x*pi))*2/3;
    dlat+=(20*Math.sin(y*pi)+40*Math.sin(y*pi/3))*2/3;
    dlat+=(160*Math.sin(y*pi/12)+320*Math.sin(y*pi/30))*2/3;
    let dlng=300+x+2*y+.1*x*x+.1*x*y+.1*Math.sqrt(Math.abs(x));
    dlng+=(20*Math.sin(6*x*pi)+20*Math.sin(2*x*pi))*2/3;
    dlng+=(20*Math.sin(x*pi)+40*Math.sin(x*pi/3))*2/3;
    dlng+=(150*Math.sin(x*pi/12)+300*Math.sin(x*pi/30))*2/3;
    const rad=lat*pi/180, magic=1-ee*Math.sin(rad)**2, sq=Math.sqrt(magic);
    return [dlat*180/((a*(1-ee))/(magic*sq)*pi),dlng*180/(a/sq*Math.cos(rad)*pi)];
  }
  function toGcj(p) { if(outside(p.lat,p.lng))return {...p}; const d=delta(p.lat,p.lng);return {...p,lat:p.lat+d[0],lng:p.lng+d[1]}; }
  function fromGcj(p) { if(outside(p.lat,p.lng))return {...p};let q={...p};for(let i=0;i<8;i++){const g=toGcj(q);q.lat-=g.lat-p.lat;q.lng-=g.lng-p.lng;}return q; }
  function toBd(p) { const g=toGcj(p),z=Math.hypot(g.lng,g.lat)+.00002*Math.sin(g.lat*pi*3000/180),t=Math.atan2(g.lat,g.lng)+.000003*Math.cos(g.lng*pi*3000/180);return {lat:z*Math.sin(t)+.006,lng:z*Math.cos(t)+.0065}; }
  function fromBd(p) { const x=p.lng-.0065,y=p.lat-.006,z=Math.hypot(x,y)-.00002*Math.sin(y*pi*3000/180),t=Math.atan2(y,x)-.000003*Math.cos(x*pi*3000/180);return fromGcj({lat:z*Math.sin(t),lng:z*Math.cos(t)}); }
  return {toGcj,fromGcj,toBd,fromBd};
})();
if(typeof module!=='undefined')module.exports=Coordinates;

class MapView {
  constructor(onAdd,onEdit,onMove,onStatus,onError) { Object.assign(this,{onAdd,onEdit,onMove,onStatus,onError});this.provider='';this.map=null;this.points=[];this.markers=[];this.edit=false;this.generation=0;this.position=null;this.config={}; }
  display(p){return this.provider==='baidu'?Coordinates.toBd(p):this.provider==='google'&&this.config.googleGcj?Coordinates.toGcj(p):p;}
  canonical(p){return this.provider==='baidu'?Coordinates.fromBd(p):this.provider==='google'&&this.config.googleGcj?Coordinates.fromGcj(p):p;}
  async load(provider,config) {
    const generation=++this.generation;
    this.onStatus('地图加载中…');
    if(provider==='google'&&!config.googleKey)throw new Error('请先在「地图设置」填写 Google Maps API Key。');
    if(provider==='baidu'&&!config.baiduKey)throw new Error('请先在「地图设置」填写百度地图 AK。');
    if(provider==='google')await this.loadScript('google-sdk',`https://maps.googleapis.com/maps/api/js?key=${encodeURIComponent(config.googleKey)}&loading=async&callback=routeLabGoogleReady&v=weekly`,'routeLabGoogleReady');
    if(provider==='baidu')await this.loadScript('baidu-sdk',`https://api.map.baidu.com/api?v=1.0&type=webgl&ak=${encodeURIComponent(config.baiduKey)}&callback=routeLabBaiduReady`,'routeLabBaiduReady');
    if(generation!==this.generation)return;
    if(this.map){if(this.provider==='osm'||this.provider==='grid')this.map.remove();else if(this.provider==='baidu'&&this.map.destroy)this.map.destroy();else if(this.provider==='google')google.maps.event.clearInstanceListeners(this.map);}
    document.getElementById('map').replaceChildren();this.markers=[];this.line=null;this.current=null;this.provider=provider;this.config=config;
    if(provider==='osm'||provider==='grid')this.createLeaflet(provider);
    else if(provider==='google')this.createGoogle();else this.createBaidu(config);
    this.setRoute(this.points);if(this.points.length)this.fit();
    this.onStatus(({osm:'OpenStreetMap',grid:'离线网格',baidu:'百度地图 · BD-09 显示',google:'Google Maps'})[provider]);
  }
  loadScript(id,url,callback) {
    if(document.getElementById(id)?.dataset.loaded==='true')return Promise.resolve();
    return new Promise((resolve,reject)=>{
      if(document.getElementById(id))return reject(new Error('地图服务仍在加载，请稍后重试。'));
      const s=document.createElement('script');s.id=id;s.src=url;s.async=true;
      const timeout=setTimeout(()=>fail('地图服务连接超时，请检查网络和密钥；也可使用离线网格。'),20000);
      const fail=msg=>{clearTimeout(timeout);s.remove();window[callback]=()=>{};reject(new Error(msg));};
      window[callback]=()=>{clearTimeout(timeout);s.dataset.loaded='true';resolve();};
      s.onerror=()=>fail('无法连接地图服务，请检查网络。');document.head.appendChild(s);
    });
  }
  createLeaflet(provider) {
    this.map=L.map('map',{zoomControl:false,doubleClickZoom:false,attributionControl:true}).setView([31.2304,121.4737],15);
    L.control.zoom({position:'topright'}).addTo(this.map);
    if(provider==='osm') {
      const layer=L.tileLayer('https://tile.openstreetmap.org/{z}/{x}/{y}.png',{maxZoom:19,attribution:'&copy; <a href="https://www.openstreetmap.org/copyright" target="_blank">OpenStreetMap</a> contributors'}).addTo(this.map);
      let errors=0;layer.on('tileerror',()=>{if(this.provider==='osm'&&++errors===3){this.onStatus('底图连接失败 · 可切换离线网格');this.onError('部分地图瓦片无法加载，路线功能仍可使用。可切换「离线坐标网格」。');}});
    } else {
      const Grid=L.GridLayer.extend({createTile:c=>{const tile=document.createElement('canvas');tile.width=tile.height=256;const ctx=tile.getContext('2d');ctx.fillStyle='#edf2f3';ctx.fillRect(0,0,256,256);for(let i=0;i<=256;i+=32){ctx.strokeStyle=i===0?'#cddbe0':'#e0e8eb';ctx.beginPath();ctx.moveTo(i,0);ctx.lineTo(i,256);ctx.moveTo(0,i);ctx.lineTo(256,i);ctx.stroke();}const p=this.map.unproject([c.x*256+10,c.y*256+20],c.z);ctx.fillStyle='#9bafb9';ctx.font='10px Consolas';ctx.fillText(`${p.lat.toFixed(4)}°  ${p.lng.toFixed(4)}°`,12,20);return tile;}});
      new Grid({maxZoom:20,attribution:'RouteLab · 坐标网格（非真实底图）'}).addTo(this.map);
    }
    this.map.on('click',e=>{if(this.edit)this.onAdd(e.latlng);});
    this.layer=L.layerGroup().addTo(this.map);
  }
  createGoogle() {
    this.map=new google.maps.Map(document.getElementById('map'),{center:{lat:31.2304,lng:121.4737},zoom:15,disableDefaultUI:true,zoomControl:true,clickableIcons:false,gestureHandling:'greedy'});
    this.map.addListener('click',e=>{if(this.edit)this.onAdd(this.canonical(e.latLng.toJSON()));});
  }
  createBaidu(config) {
    this.map=new BMapGL.Map('map');const p=Coordinates.toBd({lat:31.2304,lng:121.4737});this.map.centerAndZoom(new BMapGL.Point(p.lng,p.lat),16);this.map.enableScrollWheelZoom();this.map.disableDoubleClickZoom();this.map.addControl(new BMapGL.ZoomControl());
    this.map.addEventListener('click',e=>{if(this.edit&&e.latlng)this.onAdd(this.canonical(e.latlng));});
  }
  setRoute(points) {
    this.points=points;if(!this.map)return;
    const coords=points.map(p=>this.display(p));
    if(this.provider==='osm'||this.provider==='grid') {
      this.layer.clearLayers();this.markers=[];this.current=null;
      const path=coords.map(p=>[p.lat,p.lng]);
      // A light outline keeps the route visible over dark streets.
      L.polyline(path,{color:'#fff',weight:7,opacity:.9,interactive:false}).addTo(this.layer);
      this.line=L.polyline(path,{color:'#137e6d',weight:4,opacity:.95}).addTo(this.layer);
      coords.forEach((p,i)=>{const icon=L.divIcon({html:`<div class="route-pin">${i+1}</div>`,className:'',iconSize:[24,24],iconAnchor:[12,12]});const marker=L.marker([p.lat,p.lng],{icon,draggable:this.edit}).addTo(this.layer);marker.on('click',()=>{if(this.edit)this.onEdit(i);});marker.on('dragend',()=>this.onMove(i,marker.getLatLng()));this.markers.push(marker);});
    } else if(this.provider==='google') {
      this.markers.forEach(m=>m.setMap(null));this.line?.setMap(null);this.current?.setMap(null);this.current=null;
      this.line=new google.maps.Polyline({map:this.map,path:coords,strokeColor:'#137e6d',strokeWeight:4,strokeOpacity:.8});
      this.markers=coords.map((p,i)=>{const marker=new google.maps.Marker({position:p,map:this.map,label:String(i+1),draggable:this.edit});marker.addListener('click',()=>{if(this.edit)this.onEdit(i);});marker.addListener('dragend',e=>this.onMove(i,this.canonical(e.latLng.toJSON())));return marker;});
    } else {
      this.map.clearOverlays();this.current=null;
      this.line=new BMapGL.Polyline(coords.map(p=>new BMapGL.Point(p.lng,p.lat)),{strokeColor:'#137e6d',strokeWeight:4,strokeOpacity:.8});this.map.addOverlay(this.line);
      this.markers=coords.map((p,i)=>{const marker=new BMapGL.Marker(new BMapGL.Point(p.lng,p.lat));const label=new BMapGL.Label(String(i+1),{offset:new BMapGL.Size(7,-7)});label.setStyle({color:'#137e6d',border:'0',borderRadius:'0',padding:'1px 4px'});marker.setLabel(label);if(this.edit)marker.enableDragging();this.map.addOverlay(marker);marker.addEventListener('click',()=>{if(this.edit)this.onEdit(i);});marker.addEventListener('dragend',()=>{const pos=marker.getPosition();this.onMove(i,this.canonical({lat:pos.lat,lng:pos.lng}));});return marker;});
    }
    if(this.position)this.setPosition(this.position,false);
  }
  setPosition(state,follow) {
    this.position=state;
    if(!this.map)return;
    if(!state?.position) {
      if(!this.current)return;
      if(this.provider==='osm'||this.provider==='grid')this.layer.removeLayer(this.current);
      else if(this.provider==='google')this.current.setMap(null);
      else this.map.removeOverlay(this.current);
      this.current=null;
      return;
    }
    const p=this.display({lat:state.position.latitude,lng:state.position.longitude});
    if(this.provider==='osm'||this.provider==='grid') {
      if(!this.current)this.current=L.marker([p.lat,p.lng],{icon:L.divIcon({html:'<div class="moving-dot"></div>',className:'',iconSize:[20,20],iconAnchor:[10,10]}),interactive:false,zIndexOffset:1000}).addTo(this.layer);
      this.current.setLatLng([p.lat,p.lng]);this.current.getElement()?.firstElementChild?.classList.toggle('preview',Boolean(state.preview));
      if(follow&&!this.map.getBounds().pad(-.25).contains([p.lat,p.lng]))this.map.panTo([p.lat,p.lng],{animate:false});
    } else if(this.provider==='google') {
      if(!this.current)this.current=new google.maps.Circle({map:this.map,center:p,radius:7,fillColor:'#137e6d',fillOpacity:1,strokeColor:'#fff',strokeWeight:3,clickable:false,zIndex:2000});else this.current.setCenter(p);
      if(follow&&this.map.getBounds()&&!this.map.getBounds().contains(p))this.map.panTo(p);
    } else {
      const point=new BMapGL.Point(p.lng,p.lat);if(!this.current){this.current=new BMapGL.Circle(point,7,{fillColor:'#137e6d',fillOpacity:1,strokeColor:'#fff',strokeWeight:3});this.map.addOverlay(this.current);}else this.current.setCenter(point);
      if(follow&&!this.map.getBounds().containsPoint(point))this.map.panTo(point);
    }
  }
  setEditing(value) {if(this.edit===value)return;this.edit=value;this.markers.forEach(m=>{if(m.dragging){if(value)m.dragging.enable();else m.dragging.disable();}else if(m.setDraggable)m.setDraggable(value);else if(value)m.enableDragging();else m.disableDragging();});}
  fit(){
    if(!this.map||!this.points.length)return;
    const p=this.points.map(q=>this.display(q));
    if(this.provider==='osm'||this.provider==='grid')this.map.fitBounds(p.map(q=>[q.lat,q.lng]),{padding:[48,56],maxZoom:17,animate:false});
    else if(this.provider==='google'){
      if(p.length===1){this.map.setCenter(p[0]);this.map.setZoom(17);return;}
      const b=new google.maps.LatLngBounds();p.forEach(q=>b.extend(q));this.map.fitBounds(b,60);
    }else if(p.length===1){
      this.map.centerAndZoom(new BMapGL.Point(p[0].lng,p[0].lat),17);
    }else this.map.setViewport(p.map(q=>new BMapGL.Point(q.lng,q.lat)),{margins:[65,65,65,65]});
  }
}
