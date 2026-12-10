"""Center's bounded-memory Terrarium acquisition and native DEM pyramid producer.

Input: JSON plan; output: production directory containing terrain.tmap and provenance.
No map pixels, graph or fine-resolution terrain is invented from missing sources.
"""
import concurrent.futures
import hashlib
import io
import json
import math
import os
from pathlib import Path
import struct
import sys
import time
import urllib.request
import uuid

import numpy as np
from PIL import Image

LIMIT_LAT = 85.0511287798066
URL = 'https://elevation-tiles-prod.s3.amazonaws.com/terrarium/{z}/{x}/{y}.png'


def tile_source(cache, z, x, y):
    path = cache / str(z) / str(x) / (str(y) + '.png')
    for attempt in range(4):
        try:
            if path.exists():
                data = path.read_bytes()
            else:
                request = urllib.request.Request(URL.format(z=z, x=x, y=y), headers={'User-Agent': 'TrailMateCenter/0.0.7'})
                with urllib.request.urlopen(request, timeout=30) as response:
                    data = response.read(4 * 1024**2 + 1)
                    if len(data) > 4 * 1024**2: raise ValueError('Oversized elevation response')
                    length = response.headers.get('Content-Length')
                    if length and len(data) != int(length): raise ValueError('Truncated elevation response')
            try:
                with Image.open(io.BytesIO(data)) as image:
                    if image.size != (256,256): raise ValueError('Unexpected elevation tile size')
                    image.load(); rgb = np.asarray(image.convert('RGB'), dtype=np.float32)
            except Exception:
                # Do not retry the same corrupt cache entry four times. A peer
                # may have repaired it meanwhile; retain any different bytes.
                if path.exists() and path.read_bytes() == data: path.unlink(missing_ok=True)
                raise
            heights = rgb[:,:,0] * 256 + rgb[:,:,1] + rgb[:,:,2] / 256 - 32768
            heights[heights == -32768] = np.nan
            if not path.exists():
                path.parent.mkdir(parents=True, exist_ok=True)
                temporary = path.with_suffix('.' + uuid.uuid4().hex + '.tmp')
                try: temporary.write_bytes(data); os.replace(temporary, path)
                finally: temporary.unlink(missing_ok=True)
            return heights, dict(z=z, x=x, y=y, sha256=hashlib.sha256(data).hexdigest(), bytes=len(data))
        except Exception:
            if attempt == 3: raise
            time.sleep(.5 * (attempt + 1))


def write_grid(grid, west, south, step, source, directory, prefix, source_resolution_m=0):
    rows, columns = grid.shape
    meta = struct.pack('<4i2I2H3I', round(west*1e7), round(south*1e7), round(step*1e7), round(step*1e7),
        columns, rows, 32, 1, max(1, math.ceil(step*111320),math.ceil(source_resolution_m)), 0, 0) + bytes(8) + source
    index_path = directory / (prefix + '-index.bin'); data_path = directory / (prefix + '-data.bin')
    count = 0
    with index_path.open('wb') as index, data_path.open('wb') as data:
        for y in range(0,rows,32):
            for x in range(0,columns,32):
                block = np.asarray(grid[y:y+32,x:x+32], dtype='<i2').copy(order='C')
                height,width = block.shape
                payload = block.tobytes(); offset = data.tell()
                data.write(payload)
                index.write(struct.pack('<IIHHIQII',x,y,width,height,0,offset,len(payload),0)); count += 1
    return meta,index_path,data_path,count


def produce(plan, output):
    bounds = plan['Bounds']; west,south,east,north = [float(bounds[key]) for key in ('West','South','East','North')]
    step = float(plan['GridStepDegrees']); maximum_zoom = int(plan['MaximumZoom'])
    if not (-180 <= west < east <= 180 and -90 <= south < north <= 90) or not (0.0001 <= step <= 2) or not 0 <= maximum_zoom <= 29:
        raise ValueError('Invalid DEM bounds, step or zoom')
    columns = math.ceil((east-west)/step-1e-7)+1; rows = math.ceil((north-south)/step-1e-7)+1
    if west+(columns-1)*step > 180 or south+(rows-1)*step > 90:
        raise ValueError('Grid alignment would exceed WGS84 bounds; choose an aligned step')
    if min(columns,rows) < 2 or columns*rows > int(plan.get('MaximumDemSamples',4_000_000)):
        raise ValueError('DEM sample budget exceeded')
    requested_zoom = plan.get('SourceZoom')
    z = int(requested_zoom if requested_zoom is not None else math.ceil(math.log2(156543.03392804097/(step*111320))))
    if not 0 <= z <= 15: raise ValueError('Unsupported source elevation zoom')
    n = 1 << z
    def pixel_y(lat):
        return (1-math.asinh(math.tan(math.radians(max(-LIMIT_LAT,min(LIMIT_LAT,lat)))))/math.pi)/2*n*256-.5
    xmin = math.floor((west+180)/360*n)-1; xmax = math.floor((east+180)/360*n)+1
    ymin = max(0,math.floor((pixel_y(north)+.5)/256)-1); ymax = min(n-1,math.floor((pixel_y(south)+.5)/256)+1)
    tile_count = (xmax-xmin+1)*(ymax-ymin+1)
    if tile_count > int(plan.get('MaximumSourceTiles',5000)): raise ValueError('Elevation source tile budget exceeded')
    working_bytes = tile_count*256*256*4 + rows*columns*8
    if working_bytes > int(plan.get('MaximumWorkingBytes',16*1024**3)):
        raise ValueError('Elevation disk working-set budget exceeded')
    output = Path(output); output.mkdir(parents=True,exist_ok=False)
    def emit(record):
        line = json.dumps(record)
        print(line,flush=True)
        with (output/'progress.jsonl').open('a',encoding='utf-8') as log: log.write(line+'\n')
    mosaic = np.memmap(output/'source-mosaic.bin', mode='w+', dtype='<f4',shape=((ymax-ymin+1)*256,(xmax-xmin+1)*256))
    cache = Path(plan['CacheDirectory']); records = []
    tiles = [(x,y) for x in range(xmin,xmax+1) for y in range(ymin,ymax+1)]
    def fetch(tile):
        x,y = tile
        values,record = tile_source(cache,z,x % n,y)
        return x,y,values,record
    # Submit a bounded window; retaining one future per global tile would retain
    # all decoded arrays while an early request waits for a retry.
    with concurrent.futures.ThreadPoolExecutor(max_workers=12) as pool:
        for first in range(0,len(tiles),48):
            for x,y,values,record in pool.map(fetch,tiles[first:first+48]):
                mosaic[(y-ymin)*256:(y-ymin+1)*256,(x-xmin)*256:(x-xmin+1)*256] = values
                records.append(record)
            emit(dict(stage='elevation-sources',completed=min(first+48,len(tiles)),total=len(tiles)))
    grid = np.memmap(output/'finest-grid.bin',mode='w+',dtype='<i2',shape=(rows,columns))
    gx = ((west+np.arange(columns)*step+180)/360*n*256-.5)-xmin*256
    ix = np.floor(gx).astype(np.int64); fx = gx-ix
    ix = np.clip(ix,0,mosaic.shape[1]-2)
    for y in range(rows):
        lat = south+y*step
        if abs(lat) > LIMIT_LAT:
            grid[y,:] = -32768; continue
        gy = max(0,min(n*256-1,pixel_y(lat)))-ymin*256
        iy = max(0,min(mosaic.shape[0]-2,math.floor(gy))); fy = max(0,min(1,gy-iy))
        heights = (mosaic[iy,ix]*(1-fx)+mosaic[iy,ix+1]*fx)*(1-fy)+(mosaic[iy+1,ix]*(1-fx)+mosaic[iy+1,ix+1]*fx)*fy
        valid = np.isfinite(heights)
        if np.any(valid & ((heights < -32767) | (heights > 32767))): raise ValueError('DEM height exceeds signed metre range')
        grid[y,:] = np.where(valid,np.rint(heights),-32768).astype('<i2')
        if y % 256 == 0: emit(dict(stage='dem-grid',row=y,rows=rows))
    source = hashlib.sha256(b''.join(bytes.fromhex(record['sha256']) for record in records)).digest()[:16]
    source_resolution = 156543.03392804097/(1 << z)
    meta,index,data,count = write_grid(grid,west,south,step,source,output,'finest',source_resolution)
    meta_path = output/'terrain-meta.bin'; meta_path.write_bytes(meta)
    sections = [dict(type=1000,path=meta_path,count=1),dict(type=1001,path=index,count=count),dict(type=1002,path=data,count=rows*columns)]
    policy = [struct.pack('<QQ64sIIQ',0,0,meta,1,0,0) for _ in range(30)]
    lod_index = output/'lod-index.bin'; lod_data = output/'lod-data.bin'
    with lod_index.open('wb') as indices,lod_data.open('wb') as values:
        for level in range(1,min(maximum_zoom,8)+1):
            stride = 1 << level
            coarse = grid[::stride,::stride]
            if min(coarse.shape) < 2: break
            info,coarse_index,coarse_data,coarse_count = write_grid(coarse,west,south,step*(1<<level),source,output,'lod-'+str(level),source_resolution)
            policy[maximum_zoom-level] = struct.pack('<QQ64sIIQ',indices.tell()//32,values.tell(),info,0,0,0)
            with coarse_index.open('rb') as incoming: __import__('shutil').copyfileobj(incoming,indices,4*1024**2)
            with coarse_data.open('rb') as incoming: __import__('shutil').copyfileobj(incoming,values,4*1024**2)
            coarse_index.unlink(); coarse_data.unlink()
    first = next((z for z,row in enumerate(policy) if struct.unpack_from('<I',row,80)[0]==0),None)
    if first is not None:
        for zoom in range(first): policy[zoom] = policy[first]
    policy_path = output/'lod-policy.bin'; policy_path.write_bytes(b''.join(policy))
    sections.extend([dict(type=1020,path=policy_path,count=30),dict(type=1021,path=lod_index,count=lod_index.stat().st_size//32),dict(type=1022,path=lod_data,count=lod_data.stat().st_size//2)])
    sys.path.insert(0,plan['SdkToolsDirectory'])
    from stream_sections import write_sections
    report = write_sections(output/'terrain.tmap',plan['Name'],[round(value*1e7) for value in (west,south,west+(columns-1)*step,south+(rows-1)*step)],sections)
    report.update(plan=plan,source_tiles=records,datum='unknown',finest_samples=rows*columns,
        lod_policy='Display zoom selects a decimated grid; analytic queries use finest native DEM. No upsampling claim.',
        source_documentation='https://github.com/tilezen/joerd/blob/master/docs/formats.md',
        attribution='Terrain Tiles: https://github.com/tilezen/joerd/blob/master/docs/attribution.md')
    (output/'provenance.json').write_text(json.dumps(report,indent=2),encoding='utf-8')
    emit(dict(stage='completed',package=str(output/'terrain.tmap'),bytes=report['bytes']))


if __name__ == '__main__':
    produce(json.loads(Path(sys.argv[1]).read_text(encoding='utf-8-sig')),sys.argv[2])
