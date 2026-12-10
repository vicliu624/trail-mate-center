"""Offline checks for DEM production limits, native samples and source decoding."""
import importlib.util
import io
from pathlib import Path
import struct
import tempfile
import unittest
from email.message import Message
from unittest.mock import patch

import numpy as np
from PIL import Image

spec = importlib.util.spec_from_file_location('dem_pyramid',
    Path(__file__).resolve().parents[1]/'tools/TmapTool/prepare_dem_pyramid.py')
producer = importlib.util.module_from_spec(spec)
spec.loader.exec_module(producer)


class DemPyramidTests(unittest.TestCase):
    def test_budget_failures_precede_network_and_output_creation(self):
        base = dict(Bounds=dict(West=0,South=0,East=1,North=1),
            GridStepDegrees=.001,MaximumZoom=12,CacheDirectory='unused')
        with tempfile.TemporaryDirectory() as temporary:
            output = Path(temporary)/'not-created'
            for budget in [dict(MaximumDemSamples=10),
                           dict(MaximumSourceTiles=1),
                           dict(MaximumWorkingBytes=1)]:
                with self.subTest(budget=budget), patch.object(producer,'tile_source') as network:
                    with self.assertRaises(ValueError): producer.produce(base | budget,output)
                    network.assert_not_called()
                    self.assertFalse(output.exists())

    def test_blocks_preserve_heights_nodata_and_coordinates(self):
        with tempfile.TemporaryDirectory() as temporary:
            grid = np.arange(35*34,dtype='<i2').reshape(35,34)
            grid[2,3] = -32768
            meta,index,data,count = producer.write_grid(grid,-1,50,.001,bytes(16),Path(temporary),'test',500)
            self.assertEqual(count,4)
            self.assertEqual(struct.unpack_from('<4i',meta),(-10000000,500000000,10000,10000))
            self.assertEqual(struct.unpack_from('<I',meta,28)[0],500)
            restored = np.empty_like(grid)
            payload = data.read_bytes()
            for row in struct.iter_unpack('<IIHHIQII',index.read_bytes()):
                x,y,width,height,_,offset,size,_ = row
                restored[y:y+height,x:x+width] = np.frombuffer(payload[offset:offset+size],dtype='<i2').reshape(height,width)
            np.testing.assert_array_equal(restored,grid)

    def test_decimated_grid_retains_true_spacing_and_source_resolution(self):
        with tempfile.TemporaryDirectory() as temporary:
            grid = np.arange(81,dtype='<i2').reshape(9,9)
            meta,_,data,_ = producer.write_grid(grid[::4,::4],10,20,.004,bytes(16),Path(temporary),'coarse',100)
            self.assertEqual(struct.unpack_from('<2i',meta,8),(40000,40000))
            self.assertEqual(struct.unpack_from('<2I',meta,16),(3,3))
            self.assertGreaterEqual(struct.unpack_from('<I',meta,28)[0],445)
            np.testing.assert_array_equal(np.frombuffer(data.read_bytes(),dtype='<i2').reshape(3,3),grid[::4,::4])

    def test_cached_terrarium_decodes_numeric_height_and_nodata(self):
        with tempfile.TemporaryDirectory() as temporary:
            cache = Path(temporary); path = cache/'2/1/1.png'; path.parent.mkdir(parents=True)
            rgb = np.zeros((256,256,3),dtype=np.uint8)
            rgb[:,:,:] = [128,100,128]  # 100.5 metres
            rgb[0,0] = [0,0,0]
            stream = io.BytesIO(); Image.fromarray(rgb).save(stream,format='PNG'); path.write_bytes(stream.getvalue())
            with patch.object(producer.urllib.request,'urlopen') as network:
                heights,record = producer.tile_source(cache,2,1,1)
                network.assert_not_called()
            self.assertTrue(np.isnan(heights[0,0]))
            self.assertEqual(float(heights[1,1]),100.5)
            self.assertEqual(record['bytes'],path.stat().st_size)
            self.assertEqual(len(record['sha256']),64)

    def test_corrupt_cache_is_replaced_by_a_validated_download(self):
        with tempfile.TemporaryDirectory() as temporary:
            cache = Path(temporary); path = cache/'2/1/1.png'; path.parent.mkdir(parents=True)
            path.write_bytes(b'not a PNG')
            stream = io.BytesIO(); Image.new('RGB',(256,256),(128,42,0)).save(stream,format='PNG')
            payload = stream.getvalue()
            response = io.BytesIO(payload); response.headers = Message()
            response.headers['Content-Length'] = str(len(payload))
            with patch.object(producer.urllib.request,'urlopen',return_value=response) as network, patch.object(producer.time,'sleep'):
                heights,_ = producer.tile_source(cache,2,1,1)
                network.assert_called_once()
            self.assertEqual(path.read_bytes(),payload)
            self.assertEqual(float(heights[10,10]),42)


if __name__ == '__main__': unittest.main()
